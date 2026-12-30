using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANTests
    {
        public static void CheckYuntuFlexCANGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const uint control1 = 0x40030004, mailboxData = 0x40030088, faultStatus = 0xe000ed28;
            const uint nominalTiming = 0x01720004, initialData = 0xa5a55a5a, replacement = 0x12345678, unread = 0x39;
            const ulong gate = IPCBase + 4 * 48;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(gate, ClockEnable);
            bus.WriteDoubleWord(control1, nominalTiming);
            bus.WriteDoubleWord(mailboxData, initialData);
            bus.WriteDoubleWord(gate, 0);

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            bus.WriteDoubleWord(results, 0);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={control1}
ldr r2, ={results}
ldr r3, ={mailboxData}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
ldr r1, ={replacement}
str.n r1, [r3]
ldr r4, ={gate}
movs r1, #{ClockEnable}
str r1, [r4]
ldr r1, [r0]
str r1, [r2, #8]
ldr r1, [r3]
str r1, [r2, #12]
ldr r1, ={replacement}
str r1, [r3]
wfi
b .");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #4
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [r2]
str r1, [r0, #4]
str r1, [r2]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            try
            {
                RunFor(100_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(2, bus.ReadDoubleWord(results), "the closed CAN0 gate faults both the register load and mailbox store");
            CheckFault(results + 16, control1);
            CheckFault(results + 32, mailboxData);
            Equal(unread, bus.ReadDoubleWord(results + 4), "the faulting load preserves its destination register");
            Equal(nominalTiming, bus.ReadDoubleWord(results + 8), "reopening the gate permits reading the retained CTRL1");
            Equal(initialData, bus.ReadDoubleWord(results + 12), "the faulting store preserves the mailbox word");
            Equal(replacement, bus.ReadDoubleWord(mailboxData), "the same mailbox store succeeds after reopening the gate");
            Equal(ClockEnable, bus.ReadDoubleWord(gate), "the guest reopens only the CAN0 bus clock gate");
            Console.WriteLine("IPK FlexCAN guest gate fault checks passed");
            Environment.ExitCode = 0;

            void CheckFault(uint record, uint address)
            {
                Equal(3, bus.ReadDoubleWord(record), "the disabled bus clock causes HardFault");
                Equal(0x8200, bus.ReadDoubleWord(record + 4) & 0xff00, "CFSR reports a precise BusFault with valid BFAR");
                Equal(address, bus.ReadDoubleWord(record + 8), "BFAR records the faulting CAN0 address");
            }
        }

        public static void CheckYuntuFlexCANGuestStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var status = address + 0x20;
            const uint vectors = 0x20000000, entry = 0x20000400, results = 0x20000800;
            const uint supervisor = 1u << 23, listenOnly = 1u << 3;
            const uint nominalTiming = 0x01320004, faultMask = 3u << 4, passive = 1u << 4;
            const uint newControl = nominalTiming | listenOnly;

            Console.WriteLine(cpu.GetRuntimeCapabilities());
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(address + 4, nominalTiming);
            var newModule = bus.ReadDoubleWord(address) & ~supervisor;
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(results, uint.MaxValue);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #0x{address & 0xffff:x}
movt r0, #0x{address >> 16:x}
movw r1, #0x{newModule & 0xffff:x}
movt r1, #0x{newModule >> 16:x}
movw r2, #0x{newControl & 0xffff:x}
movt r2, #0x{newControl >> 16:x}
movw r4, #0x{results & 0xffff:x}
movt r4, #0x{results >> 16:x}
.rept 100
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r4]
wfi
b .");

            var writes = new List<(long Offset, uint Value)>();
            uint beforeDeadline = uint.MaxValue, afterDeadline = uint.MaxValue;
            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }
            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                // Nine setup instructions and 100 NOPs precede STMIA at 100 MIPS.
                // The model publishes FLTCONF after one 2 us nominal CAN bit.
                machine.ScheduleAction(TimeInterval.FromNanoseconds(3_060), time => beforeDeadline = bus.ReadDoubleWord(status) & faultMask);
                machine.ScheduleAction(TimeInterval.FromNanoseconds(3_150), time => afterDeadline = bus.ReadDoubleWord(status) & faultMask);
            }

            bus.SetHookBeforePeripheralWrite<uint>(can, RecordWrite);
            cpu.AddHook(entry, RecordEntry);
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            try
            {
                RunFor(6_000);
            }
            finally
            {
                cpu.IsHalted = true;
                cpu.RemoveHook(entry, RecordEntry);
                bus.SetHookBeforePeripheralWrite<uint>(can, null);
            }

            Equal(2, (uint)writes.Count, "STMIA dispatches CAN0 MCR and CTRL1 writes exactly once each");
            if(writes[0] != (0L, newModule) || writes[1] != (4L, newControl))
            {
                throw new RecoverableException("STMIA writes MCR before CTRL1 with distinct values");
            }
            Equal((uint)address + 8, bus.ReadDoubleWord(results), "STMIA writes back the TIMER address");
            Equal(0, bus.ReadDoubleWord(address) & supervisor, "the MCR write clears SUPV in Freeze");
            Equal(newControl, bus.ReadDoubleWord(address + 4), "the CTRL1 write selects Listen-Only");
            Equal(0, beforeDeadline, "FLTCONF remains Error Active before the guest CTRL1 deadline");
            Equal(passive, afterDeadline, "FLTCONF reports Error Passive one nominal bit after the guest write");
            Console.WriteLine("Guest STMIA writes CAN0 MCR and CTRL1 once at the guest deadline");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANTimerSyncWriteCollision(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var timer = address + 8;
            const uint halt = 1u << 28, timerSync = 1u << 5, rxEmpty = 4u << 24, identifier = 0x321;
            const uint write = 0x1234;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004 | timerSync);
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, identifier << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(address, bus.ReadDoubleWord(address) & ~halt);
            var frame = new CANMessageFrame(identifier, new byte[] { 0xa5 });

            bus.WriteDoubleWord(timer, write);
            can.OnFrameReceived(frame);
            Equal(0, bus.ReadDoubleWord(timer), "TSYN resets TIMER when reception follows a coincident CPU write");

            bus.WriteDoubleWord(timer, write);
            Equal(0, bus.ReadDoubleWord(timer), "TSYN discards a coincident CPU write after reception");

            RunFor(1);
            bus.WriteDoubleWord(timer, write);
            Equal(write, bus.ReadDoubleWord(timer), "A later CPU write can set TIMER");

            CheckTimerSyncAfterLegacyFifoReservation(machine, bus);
            Console.WriteLine("IPK FlexCAN TIMER synchronization collision checked");
            Environment.ExitCode = 0;
        }

        private static void CheckTimerSyncAfterLegacyFifoReservation(IMachine machine, IBusController bus)
        {
            const uint halt = 1u << 28, fifoEnable = 1u << 29, timerSync = 1u << 5, rxEmpty = 4u << 24;
            const uint fifoId = 0x320, firstId = 0x321, nextId = 0x322, fifoFlag = 1u << 5, initialTimer = 0x4321;
            var payload = new byte[] { 0xa5 };
            // The original firmware configures 72 filters on CAN0 and 16 on CAN1.
            foreach(var (number, rffn, firstIndex, maxMailbox) in new (int, uint, int, uint)[] { (0, 8, 24, 63), (1, 1, 10, 31) })
            {
                var instance = Instances[number];
                var can = (YuntuFlexCAN)machine[$"sysbus.can{number}"];
                var address = instance.BaseAddress;
                var timer = address + 8;
                var flags = address + InterruptFlag1;
                var firstMailbox = address + Mailbox0 + (uint)firstIndex * MailboxStride;
                var followingMailbox = firstMailbox + MailboxStride;
                var firstFlag = 1u << firstIndex;
                var nextFlag = firstFlag << 1;

                can.Reset();
                bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
                bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | fifoEnable | maxMailbox;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004 | timerSync);
                bus.WriteDoubleWord(address + 0x34, rffn << 24);
                bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
                bus.WriteDoubleWord(address + LegacyFilter0, fifoId << 19);
                bus.WriteDoubleWord(firstMailbox + 4, firstId << 18);
                bus.WriteDoubleWord(firstMailbox, rxEmpty);
                bus.WriteDoubleWord(followingMailbox + 4, nextId << 18);
                bus.WriteDoubleWord(followingMailbox, rxEmpty);
                bus.WriteDoubleWord(address, frozen & ~halt);

                bus.WriteDoubleWord(timer, initialTimer);
                can.OnFrameReceived(new CANMessageFrame(fifoId, payload));
                Equal(fifoFlag, bus.ReadDoubleWord(flags), $"CAN{number} accepts the FIFO frame");
                Equal(initialTimer, bus.ReadDoubleWord(timer), $"CAN{number} FIFO reception preserves TIMER");

                can.OnFrameReceived(new CANMessageFrame(nextId, payload));
                Equal(fifoFlag | nextFlag, bus.ReadDoubleWord(flags), $"CAN{number} accepts the frame in MB{firstIndex + 1}");
                Equal(initialTimer, bus.ReadDoubleWord(timer), $"CAN{number} MB{firstIndex + 1} reception preserves TIMER");

                can.OnFrameReceived(new CANMessageFrame(firstId, payload));
                Equal(fifoFlag | firstFlag | nextFlag, bus.ReadDoubleWord(flags), $"CAN{number} accepts the frame in MB{firstIndex}");
                Equal(0, bus.ReadDoubleWord(timer), $"CAN{number} MB{firstIndex} is the TSYN mailbox after the FIFO reservation");
            }
        }

        public static void CheckYuntuCAN1FirmwareLegacyFIFOFilters(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[1];
            var can = (YuntuFlexCAN)machine["sysbus.can1"];
            var address = instance.BaseAddress;
            var flags = address + InterruptFlag1;
            var fifo = address + Mailbox0;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, individualMasks = 1u << 16, available = 1u << 5;
            const uint unusedId = 0x7ff, rffn = 1, maxMailbox = 31;
            const int filterCount = 16;
            var identifiers = new uint[] { 0xf1, 0xf2, 0xf3, 0xf5, 0xf7 };
            var irq = instance.WarningIRQ + 3;
            var irqOffset = 4ul * (ulong)(irq / 32);
            var irqBit = 1u << (irq % 32);

            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = (bus.ReadDoubleWord(address) & ~(0x7fu | individualMasks)) | fifoEnable | maxMailbox;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004);
            bus.WriteDoubleWord(address + 0x34, rffn << 24);
            bus.WriteDoubleWord(address + LegacyFifoMask, 0x3ff80000);
            for(var index = 0; index < filterCount; index++)
            {
                var identifier = index < identifiers.Length ? identifiers[index] : unusedId;
                bus.WriteDoubleWord(address + LegacyFilter0 + (uint)index * sizeof(uint), identifier << 19);
            }
            bus.WriteDoubleWord(address + InterruptMask1, available);
            bus.WriteDoubleWord(address, frozen & ~halt);
            WaitForBusIntegration();

            for(var index = 0; index < identifiers.Length; index++)
            {
                var identifier = identifiers[index];
                CheckAccepted($"{identifier:X3}#A5", (uint)index, identifier << 18);
            }
            CheckAccepted("7FF#A5", (uint)identifiers.Length, unusedId << 18);
            const uint extended = 0x03c4005a; // Standard prefix 0xF1 with unrelated extension bits.
            CheckAccepted($"{extended:X8}#A5", 0, extended);

            can.QueueReplayFrame("0F4#A5");
            can.QueueReplayFrame("7FE#A5");
            RunFor(400_000);
            Equal(0, bus.ReadDoubleWord(flags) & available, "Adjacent unmatched identifiers do not enter the CAN1 FIFO");
            Equal(0, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqBit, "Rejected identifiers do not pend the CAN1 mailbox IRQ");

            CheckGuestFifoAcknowledge();
            Console.WriteLine("IPK CAN1 firmware legacy FIFO filters checked");
            Environment.ExitCode = 0;

            void CheckGuestFifoAcknowledge()
            {
                const uint warning = 1u << 6, overflow = 1u << 7, fifoDepth = 6;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                bus.WriteDoubleWord(address + InterruptMask1, 0);
                for(var payload = 0u; payload < fifoDepth; payload++)
                {
                    can.QueueReplayFrame($"0F1#{payload:X2}");
                }
                RunFor(800_000);
                Equal(available | warning, bus.ReadDoubleWord(flags) & (available | warning | overflow), "Six CAN1 frames fill the FIFO");
                Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "The full FIFO leaves the masked IRQ low");
                CheckIRQWrite(machine, can.Mailbox0To15, address + InterruptMask1, warning, asserted: true, "IMASK1");
                Equal(warning, bus.ReadDoubleWord(address + InterruptMask1), "The guest enables only the FIFO warning");
                Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "Unmasking BUF6I exposes the pending FIFO warning");
                Equal(0, bus.ReadDoubleWord(fifo + 8), "The CPU reads the first queued frame before acknowledging it");

                can.QueueReplayFrame("0F1#A5");
                RunFor(108_000); // 2 us arbitration and 53 bits through EOF; 2 us remain until move-in.
                Equal(0, bus.ReadDoubleWord(flags) & overflow, "The seventh frame has not reached FIFO move-in yet");
                cpu.Reset();
                CheckIRQWrite(machine, can.Mailbox0To15, flags, available | warning, asserted: false, "IFLAG1");
                Equal(overflow | available, bus.ReadDoubleWord(flags) & (available | warning | overflow),
                    "The seventh frame overflows the FIFO before the guest frees the first slot");
                for(var payload = 1u; payload < fifoDepth; payload++)
                {
                    Equal(payload << 24, bus.ReadDoubleWord(fifo + 8), "The acknowledgement advances the original queued frames in order");
                    bus.WriteDoubleWord(flags, available);
                }
                Equal(overflow, bus.ReadDoubleWord(flags) & (available | warning | overflow), "The overflowed frame never appears at the FIFO output");
                bus.WriteDoubleWord(flags, overflow);
            }

            void CheckAccepted(string frame, uint slot, uint storedId)
            {
                can.QueueReplayFrame(frame);
                RunFor(200_000);
                Equal(available, bus.ReadDoubleWord(flags) & available, $"{frame} reaches the CAN1 FIFO");
                Equal(slot, bus.ReadDoubleWord(address + 0x4c), $"{frame} reports the first matching format-A filter");
                Equal(storedId, bus.ReadDoubleWord(fifo + 4), $"{frame} preserves its identifier in the FIFO");
                Equal(0xa5000000, bus.ReadDoubleWord(fifo + 8), $"{frame} preserves its payload in the FIFO");
                Equal(irqBit, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqBit, "FIFO availability pends the CAN1 mailbox IRQ");
                bus.WriteDoubleWord(flags, available);
                Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "Acknowledging the only frame deasserts the CAN1 mailbox IRQ");
                bus.WriteDoubleWord(NvicClearPending + irqOffset, irqBit);
            }
        }

        public static void CheckYuntuFlexCANGuestFIFOByteReads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, halt = 1u << 28, fifoEnable = 1u << 29, available = 1u << 5;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            cpu.IsHalted = true;
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(address) | fifoEnable;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01720004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + LegacyFilter0, 0x721u << 19);
            bus.WriteDoubleWord(address + LegacyFifoMask, 0x3ff80000);
            bus.WriteDoubleWord(address, frozen & ~halt);
            WaitForBusIntegration();

            QueueTransferDataFrames(can);
            Equal(available, bus.ReadDoubleWord(address + InterruptFlag1), "CAN0 has a pending diagnostic request");
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "the FIFO interrupt starts masked");

            // FlexCAN places the first byte of each payload word in its most significant lane.
            cpu.AssembleBlock(entry, $@"
movw r0, #{address & 0xffff}
movt r0, #{address >> 16}
movs r1, #{available}
.rept 7
nop
.endr
str.n r1, [r0, #{InterruptMask1}]
nop
ldrb.w r2, [r0, #{Mailbox0 + 11}]
nop
ldrb.w r3, [r0, #{Mailbox0 + 8}]
nop
ldrb.w r4, [r0, #{Mailbox0 + 15}]
nop
ldrb.w r5, [r0, #{Mailbox0 + 12}]
nop
str.n r1, [r0, #{InterruptFlag1}]
nop
ldr.n r6, [r0, #{InterruptFlag1}]
nop
ldrb.w r7, [r0, #{Mailbox0 + 11}]
nop
ldrb.w r8, [r0, #{Mailbox0 + 8}]
nop
ldrb.w r9, [r0, #{Mailbox0 + 15}]
nop
ldrb.w r10, [r0, #{Mailbox0 + 12}]
nop
str.n r1, [r0, #{InterruptFlag1}]
nop
ldr.w r11, [r0, #{InterruptFlag1}]
wfi
b .");
            CheckGuestFifoReads(machine, entry, can.Mailbox0To15, new (ulong, long, uint)[] {
                (1_200, 0x8b, 0x18), (1_400, 0x88, 0x01), (1_600, 0x8f, 0xa1), (1_800, 0x8c, 0xd4),
                (2_200, (long)InterruptFlag1, available),
                (2_400, 0x8b, 0x21), (2_600, 0x88, 0x07), (2_800, 0x8f, 0x58), (3_000, 0x8c, 0x8b),
                (3_400, (long)InterruptFlag1, 0),
            });
            Console.WriteLine("CAN0 guest FIFO byte reads follow both TransferData frames and the final IRQ acknowledgement");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANGuestEnhancedFIFO(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, halt = 1u << 28, fdEnable = 1u << 11, fifoEnable = 1u << 31;
            const uint available = 1u << 28, empty = 1u << 17;
            const long interrupts = EnhancedFifoControl + 4, status = EnhancedFifoControl + 8, output = 0x2000;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            cpu.IsHalted = true;
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(address) | fdEnable;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01720004);
            bus.WriteDoubleWord(address + EnhancedFifoControl, fifoEnable | 2); // Watermark at three frames.
            bus.WriteDoubleWord(address + 0x3000, (0x721u << 16) | 0xfff);
            bus.WriteDoubleWord(address, frozen & ~halt);
            WaitForBusIntegration();
            QueueTransferDataFrames(can);
            Equal(available | 2, bus.ReadDoubleWord(address + status), "CAN0 has two frames below the enhanced FIFO watermark");
            Equal(0, can.EnhancedFifoIRQ.IsSet ? 1u : 0u, "ERFDA starts masked");

            cpu.AssembleBlock(entry, $@"
movw r0, #{(address + interrupts) & 0xffff}
movt r0, #{address >> 16}
movs r1, #1
lsls r1, r1, #28
movw r12, #{(address + output) & 0xffff}
movt r12, #{address >> 16}
.rept 4
nop
.endr
str.n r1, [r0]
nop
ldr.n r2, [r0]
nop
ldr.n r3, [r0, #4]
nop
ldr.w r4, [r12, #8]
nop
ldrb.w r5, [r12, #15]
nop
str.n r1, [r0, #4]
nop
ldr.n r6, [r0, #4]
nop
ldr.w r7, [r12, #4]
nop
ldr.w r8, [r12, #8]
nop
ldrb.w r9, [r12, #15]
nop
ldr.w r10, [r12, #12]
nop
str.n r1, [r0, #4]
nop
ldr.w r11, [r0, #4]
wfi
b .");
            CheckGuestFifoReads(machine, entry, can.EnhancedFifoIRQ, new (ulong, long, uint)[] {
                (1_200, interrupts, available), (1_400, status, available | 2),
                (1_600, output + 8, 0x18023601), (1_800, output + 15, 0xa1),
                (2_200, status, available | 1), (2_400, output + 4, 0x721u << 18),
                (2_600, output + 8, 0x21e5f607), (2_800, output + 15, 0x58),
                (3_000, output + 12, 0x58697a8b), (3_400, status, empty),
            });
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1), "enhanced FIFO service leaves mailbox flags clear");
            Console.WriteLine("CAN0 guest enhanced FIFO reads and ERFDA acknowledgements follow both TransferData frames");
            Environment.ExitCode = 0;
        }

        private static void QueueTransferDataFrames(YuntuFlexCAN can)
        {
            // TransferData first frame (2050 bytes) and the first consecutive frame.
            can.QueueReplayFrame("721#18023601A1B2C3D4");
            can.QueueReplayFrame("721#21E5F60758697A8B");
            RunFor(600_000);
        }

        private static void CheckGuestFifoReads(IMachine machine, uint entry, GPIO irq,
            (ulong Time, long Offset, uint Value)[] expected)
        {
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var reads = new List<(ulong Time, long Offset)>();
            var edges = new List<(ulong Time, bool High)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
            T RecordRead<T>(T value, long offset)
            {
                reads.Add((machine.ClockSource.CurrentValue.Ticks - start, offset));
                return value;
            }

            bus.SetHookAfterPeripheralRead<byte>(can, RecordRead);
            bus.SetHookAfterPeripheralRead<uint>(can, RecordRead);
            irq.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                RunFor(6_000);
            }
            finally
            {
                cpu.IsHalted = true;
                irq.RemoveStateChangedHook(RecordIRQ);
                bus.SetHookAfterPeripheralRead<uint>(can, null);
                bus.SetHookAfterPeripheralRead<byte>(can, null);
            }

            if(reads.Count != expected.Length)
            {
                throw new RecoverableException($"Unexpected CAN0 FIFO reads: {string.Join(", ", reads)}");
            }
            for(var i = 0; i < expected.Length; i++)
            {
                var (time, offset, value) = expected[i];
                if(reads[i] != (time, offset))
                {
                    throw new RecoverableException($"Expected CAN0 +0x{offset:x} at {time} ns, got {reads[i]}");
                }
                Equal(value, (uint)cpu.GetRegister(i + 2).RawValue, $"CAN0 +0x{offset:x} in R{i + 2} at {time} ns");
            }
            if(edges.Count != 2 || edges[0] != (1_000UL, true) || edges[1] != (3_200UL, false))
            {
                throw new RecoverableException($"CAN0 FIFO IRQ must stay high from unmasking at 1000 ns until the second W1C at 3200 ns, got {string.Join(", ", edges)}");
            }
        }

        public static void CheckYuntuFlexCANLegacyFIFOInterruptRemap(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var flags = address + InterruptFlag1;
            var mask = address + InterruptMask1;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, rxEmpty = 4u << 24;
            const uint mailbox0Flag = 1, remappedFlags = 0x1e, retainedFlag = 1u << 8, framesAvailable = 1u << 5;
            const uint fifoId = 0x321;
            var mailboxes = new uint[] { 0, 1, 2, 3, 4, 8 };

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            foreach(var index in mailboxes)
            {
                var mailbox = address + Mailbox0 + index * MailboxStride;
                bus.WriteDoubleWord(mailbox + 4, (0x120 + index) << 18);
                bus.WriteDoubleWord(mailbox, rxEmpty);
            }
            bus.WriteDoubleWord(mask, mailbox0Flag | remappedFlags);
            var frozen = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            foreach(var index in mailboxes)
            {
                can.OnFrameReceived(new CANMessageFrame(0x120 + index, new byte[] { 0xa5 }));
            }
            Equal(mailbox0Flag | remappedFlags | retainedFlag, bus.ReadDoubleWord(flags), "Mailbox reception latches BUF0I through BUF4I and BUF8I");
            Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "The low mailbox group asserts IRQ for the enabled flags");

            bus.WriteDoubleWord(mcr, (frozen & ~halt) | fifoEnable);
            Equal(mailbox0Flag | remappedFlags | retainedFlag, bus.ReadDoubleWord(flags), "A rejected RFEN write in Normal preserves the flags");
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(mcr, frozen | fifoEnable);
            Equal(fifoEnable, bus.ReadDoubleWord(mcr) & fifoEnable, "RFEN remaps the low mailboxes in Freeze");
            Equal(retainedFlag, bus.ReadDoubleWord(flags) & ~mailbox0Flag, "RFEN clears the remapped flags and preserves BUF8I");
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "Remapped BUF0I cannot drive the mailbox IRQ");
            Equal(0, can.IRQ.IsSet ? 1u : 0u, "Remapped BUF0I cannot drive the aggregate IRQ");

            bus.WriteDoubleWord(address + LegacyFilter0, fifoId << 19);
            bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
            bus.WriteDoubleWord(mask, 0);
            bus.WriteDoubleWord(mask, mailbox0Flag | framesAvailable);
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "Unmasking BUF0I in FIFO mode does not revive the old interrupt");
            bus.WriteDoubleWord(mcr, (frozen | fifoEnable) & ~halt);
            can.OnFrameReceived(new CANMessageFrame(fifoId, new byte[] { 0x5a }));
            Equal(framesAvailable, bus.ReadDoubleWord(flags) & framesAvailable, "A received FIFO frame raises BUF5I");
            Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "BUF5I still drives the shared FIFO IRQ");
            bus.WriteDoubleWord(flags, framesAvailable);
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "Acknowledging the FIFO frame deasserts the IRQ");

            Console.WriteLine("IPK FlexCAN legacy FIFO interrupt remap checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANLegacyFIFOFlushFlags(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, dmaEnable = 1u << 15;
            const uint flush = 1, framesAvailable = 1u << 5, frameId = 0x321;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            CheckFlush(0, framesAvailable);
            CheckFlush(dmaEnable, 0);
            Console.WriteLine("IPK FlexCAN legacy FIFO flush flag checks passed");
            Environment.ExitCode = 0;

            void CheckFlush(uint dma, uint expectedFlag)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(mcr) | fifoEnable | dma;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + LegacyFilter0, frameId << 19);
                bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
                bus.WriteDoubleWord(address + InterruptMask1, framesAvailable);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0xa5 }));
                Equal(framesAvailable, bus.ReadDoubleWord(flags) & framesAvailable, "receiving a frame sets BUF5I");

                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(flags, flush);
                Equal(expectedFlag, bus.ReadDoubleWord(flags) & framesAvailable, "only the DMA flush clears BUF5I");
                Equal(dma == 0 ? 1u : 0u, can.Mailbox0To15.IsSet ? 1u : 0u, "the CPU interrupt follows the retained flag");
                if(dma == 0)
                {
                    bus.WriteDoubleWord(flags, framesAvailable);
                    Equal(0, bus.ReadDoubleWord(flags) & framesAvailable, "W1C clears the retained flag on an empty FIFO");
                }

                bus.WriteDoubleWord(mcr, frozen & ~halt);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0x5a }));
                Equal(0x5a000000, bus.ReadDoubleWord(address + Mailbox0 + 8), "a new frame replaces the flushed FIFO head");
            }
        }

        public static void CheckYuntuFlexCANFractionalProtocolClockTimer(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var control1 = address + 4;
            var timer = address + 8;
            var ipcClock = IPCBase + 4 * instance.ClockIndex;
            const ulong clockSource = 0x4007c000, dividers = 0x4007c004, clockStatus = 0x4007c008, pllControl = 0x4007c020;
            const uint pllSource = 1, pllLock = 1u << 5;
            const uint moduleDisable = 1u << 31, halt = 1u << 28, peripheralClock = 1u << 13;
            const uint nominalTiming = 0x04320000; // Five PE cycles per quantum, twelve quanta per bit.

            bus.WriteDoubleWord(dividers, 0x101); // Core /1, Fast Bus /2, Slow Bus /2.
            bus.WriteDoubleWord(pllControl, 0x00180a11); // FIRC 96 MHz × 25 / (2 × 11).
            bus.WriteDoubleWord(clockSource, pllSource);
            RunFor(600_000);
            Equal(pllLock | pllSource, bus.ReadDoubleWord(clockStatus) & (pllLock | 3u), "the fractional PLL drives the system clock");

            bus.WriteDoubleWord(ipcClock, ClockEnable);
            var frozen = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mcr, frozen | moduleDisable);
            bus.WriteDoubleWord(control1, peripheralClock);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(control1, nominalTiming | peripheralClock);
            Equal(nominalTiming | peripheralClock, bus.ReadDoubleWord(control1), "CAN0 uses the divided Fast Bus clock");
            bus.WriteDoubleWord(timer, 0);
            bus.WriteDoubleWord(mcr, frozen & ~halt);

            RunFor(1_099);
            Equal(0, bus.ReadDoubleWord(timer), "the first 60-cycle bit has one nanosecond remaining");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(timer), "TIMER increments at the exact fractional-clock bit boundary");
            RunFor(1_100);
            Equal(2, bus.ReadDoubleWord(timer), "the next bit also takes exactly 1100 nanoseconds");

            RunFor(550);
            bus.WriteDoubleWord(ipcClock, 0);
            RunFor(5_000);
            bus.WriteDoubleWord(ipcClock, ClockEnable);
            RunFor(549);
            Equal(2, bus.ReadDoubleWord(timer), "a gate pause retains the partial bit without counting the stopped clock");
            RunFor(1);
            Equal(3, bus.ReadDoubleWord(timer), "the timer resumes at the old fractional-clock boundary");

            RunFor(550);
            bus.WriteDoubleWord(ipcClock, 0);
            bus.WriteDoubleWord(dividers, 0x301); // Fast Bus /4 while CAN0 is gated.
            RunFor(5_000);
            bus.WriteDoubleWord(ipcClock, ClockEnable);
            RunFor(1_099);
            Equal(3, bus.ReadDoubleWord(timer), "the new divider preserves thirty remaining PE cycles");
            RunFor(1);
            Equal(4, bus.ReadDoubleWord(timer), "the remaining PE cycles use the new fractional-clock period");

            bus.WriteDoubleWord(dividers, 0x101);
            WaitForBusIntegration(1_100);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            can.SetHostAck(true);
            var transmit = address + Mailbox0;
            var flags = address + InterruptFlag1;
            bus.WriteDoubleWord(transmit + 4, 0x123u << 18);
            bus.WriteDoubleWord(transmit + 8, 0xa5000000);
            bus.WriteDoubleWord(transmit, 0x0c010000);
            RunFor(61_399); // The 2 us arbitration slot and 54 wire bits end one nanosecond later.
            Equal(0, bus.ReadDoubleWord(flags) & 1, "TX is pending one nanosecond before fractional-clock EOF");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "TX reaches EOF at the exact fractional-clock deadline");

            RunFor(3_300);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(control1, 0x03320000 | peripheralClock | 4); // 64 PE cycles, 1173⅓ ns per bit.
            var control2 = address + 0x34;
            bus.WriteDoubleWord(control2, (bus.ReadDoubleWord(control2) & ~(3u << 6)) | (1u << 6)); // Capture at EOF.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            var receive = transmit + MailboxStride;
            bus.WriteDoubleWord(receive + 4, 0x123u << 18);
            bus.WriteDoubleWord(receive, 4u << 24);
            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration(1_174);

            const uint timestampBase = 0x12340000;
            bus.WriteDoubleWord(transmit, 0x0c010000);
            RunFor(188);
            // Put a counter edge at 64,188 ns, one nanosecond after the self-reception capture.
            can.ConfigureHighResolutionTimer(1_000_000, timestampBase);
            RunFor(65_360 - 188);
            Equal(3, bus.ReadDoubleWord(flags) & 3, "both mailboxes complete at fractional-clock EOF");
            Equal(timestampBase + 65, bus.ReadDoubleWord(address + 0xc30), "TX captures at the end of the seventh EOF bit");
            Equal(timestampBase + 63, bus.ReadDoubleWord(address + 0xc34), "self-reception captures at the cumulative sixth EOF bit boundary");
            Console.WriteLine("IPK FlexCAN fractional protocol clock TIMER checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANGlobalMaskProtection(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, disable = 1u << 31, fifoEnable = 1u << 29;
            const uint exactMask = uint.MaxValue, identifier = 0x522, rxEmpty = 4u << 24;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);

            CheckProtection(address + 0x10, mode: 0, received: 1);
            CheckProtection(address + LegacyFifoMask, fifoEnable, received: 1u << 5);
            Console.WriteLine("IPK FlexCAN global mask protection checks passed");
            Environment.ExitCode = 0;

            void CheckProtection(ulong mask, uint mode, uint received)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(mcr) | mode;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s at 16 MHz.
                bus.WriteDoubleWord(mask, exactMask);
                if(mode == fifoEnable)
                {
                    for(var i = 0ul; i < 8; i++)
                    {
                        bus.WriteDoubleWord(address + LegacyFilter0 + i * sizeof(uint), identifier << 19);
                    }
                }
                else
                {
                    bus.WriteDoubleWord(mailbox + 4, identifier << 18);
                    bus.WriteDoubleWord(mailbox, rxEmpty);
                }

                bus.WriteDoubleWord(mcr, frozen | disable);
                bus.WriteDoubleWord(mask, 0);
                bus.WriteDoubleWord(mcr, frozen);
                Equal(exactMask, bus.ReadDoubleWord(mask), "Module Disable protects the programmed global mask");

                bus.WriteDoubleWord(mcr, frozen & ~halt);
                bus.WriteDoubleWord(mask, 0);
                Equal(exactMask, bus.ReadDoubleWord(mask), "Normal mode protects the programmed global mask");
                WaitForBusIntegration();
                can.QueueReplayFrame("523#A5");
                RunFor(200_000);
                Equal(0, bus.ReadDoubleWord(flags) & received, "The original mask still rejects a different identifier");

                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(mask, 0);
                Equal(0, bus.ReadDoubleWord(mask), "Freeze permits changing the global mask");
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
                can.QueueReplayFrame("523#A5");
                RunFor(200_000);
                Equal(received, bus.ReadDoubleWord(flags) & received, "The mask programmed in Freeze admits the different identifier");
                Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "The admitted frame delivers its payload");
            }
        }

        public static void CheckYuntuFlexCANPretendedNetworkingIdentifiers(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var status = address + 0xb08;
            const uint halt = 1u << 28, doze = 1u << 18, networkingEnable = 1u << 14, wakeOnMatch = 1u << 16;
            const uint ide = 1u << 30, compareType = 3u << 29, fullIdMask = 0x1fffffffu;
            const uint standardIdBits = 0x123u << 18, extensionBits = 0x34567u;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);

            CheckWake(0, standardIdBits | extensionBits, fullIdMask, "122#A5", "123#A5");
            CheckWake(1, standardIdBits | extensionBits, 0, "122#A5", "123#A5");
            CheckWake(2, standardIdBits | extensionBits, 0, "124#A5", "123#A5");
            CheckWake(3, standardIdBits | extensionBits, (0x125u << 18) | 1u, "126#A5", "123#A5");
            CheckWake(3, standardIdBits | extensionBits, (0x125u << 18) | 1u, "126#A5", "125#A5");
            CheckWake(0, ide | standardIdBits | 1u, fullIdMask, "048C0000#A5", "048C0001#A5");
            CheckWake(3, ide | standardIdBits | 1u, standardIdBits | 3u, "048C0000#A5", "048C0003#A5");

            Console.WriteLine("IPK FlexCAN Pretended Networking identifier checks passed");
            Environment.ExitCode = 0;

            void CheckWake(uint scheme, uint target, uint upperOrMask, string rejected, string accepted)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(mcr) | networkingEnable;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s at 16 MHz.
                bus.WriteDoubleWord(address + 0xb00, wakeOnMatch | (scheme << 2));
                bus.WriteDoubleWord(address + 0xb0c, target);
                bus.WriteDoubleWord(address + 0xb1c, compareType | upperOrMask);
                var normal = frozen & ~halt;
                bus.WriteDoubleWord(mcr, normal);
                bus.WriteDoubleWord(mcr, normal | doze);

                can.QueueReplayFrame(rejected);
                RunFor(200_000);
                Equal(0, bus.ReadDoubleWord(status), $"scheme {scheme} rejects {rejected}");
                Equal(doze, bus.ReadDoubleWord(mcr) & doze, "a rejected frame leaves CAN0 in Doze");
                can.QueueReplayFrame(accepted);
                RunFor(200_000);
                Equal(wakeOnMatch | 0x100, bus.ReadDoubleWord(status), $"scheme {scheme} accepts {accepted}");
                Equal(0, bus.ReadDoubleWord(mcr) & doze, "a matching frame wakes CAN0 from Doze");
                Equal(1, can.WakeUp.IsSet ? 1u : 0u, "a matching frame asserts the wake interrupt");
            }
        }

        public static void CheckYuntuFlexCANPretendedNetworkingRxRemux(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var status = address + 0xb08;
            var wakeBuffer = address + 0xb40;
            var canFunction = (uint)instance.RxMuxFunction << 8;
            const uint gpioFunction = 1u << 8, halt = 1u << 28, doze = 1u << 18;
            const uint networkingEnable = 1u << 14, wakeOnMatch = 1u << 16, identifier = 0x123;

            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, canFunction);
            var frozen = bus.ReadDoubleWord(mcr) | networkingEnable;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0xb00, wakeOnMatch);
            bus.WriteDoubleWord(address + 0xb0c, identifier << 18);
            bus.WriteDoubleWord(address + 0xb1c, 0x7ffu << 18 | (3u << 29));
            var normal = frozen & ~halt;
            bus.WriteDoubleWord(mcr, normal);
            WaitForBusIntegration();
            bus.WriteDoubleWord(mcr, normal | doze);

            can.QueueReplayFrame("123#A5");
            RunFor(40_000); // The frame starts at 2 us and ends at 110 us.
            bus.WriteDoubleWord(instance.RxMuxRegister, gpioFunction);
            RunFor(40_000);
            bus.WriteDoubleWord(instance.RxMuxRegister, canFunction);
            RunFor(40_000);
            Equal(0, bus.ReadDoubleWord(status), "PN discards a frame interrupted by RX remux before EOF");
            Equal(0, bus.ReadDoubleWord(wakeBuffer + 8), "the interrupted frame leaves the wake buffer empty");
            Equal(doze, bus.ReadDoubleWord(mcr) & doze, "the interrupted frame leaves the controller in Doze");
            Equal(0, can.WakeUp.IsSet ? 1u : 0u, "the interrupted frame never asserts the wake IRQ");

            can.QueueReplayFrame("123#5A");
            RunFor(120_000);
            Equal(wakeOnMatch | 0x100, bus.ReadDoubleWord(status), "an intact frame raises WUMF and increments MCOUNTER once");
            Equal(0x5a000000, bus.ReadDoubleWord(wakeBuffer + 8), "the wake buffer receives the intact frame");
            Equal(0, bus.ReadDoubleWord(mcr) & doze, "the intact frame exits Doze");
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "the intact frame asserts the wake IRQ");
            Console.WriteLine("IPK FlexCAN Pretended Networking RX remux checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANPretendedNetworkingFastBusTimeout(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var control1 = address + 4;
            var pnControl = address + 0xb00;
            var pnTiming = address + 0xb04;
            var pnStatus = address + 0xb08;
            const uint halt = 1u << 28, moduleDisable = 1u << 31, networkingEnable = 1u << 14;
            const uint doze = 1u << 18, timeout = 1u << 17, peripheralClock = 1u << 13;
            const uint nominalTiming = 0x02320004; // 48 PE cycles per bit at 48 MHz.

            StartFxosc(bus);
            Equal(48_000_000, (uint)scu.FastBusFrequency, "the Fast Bus supplies a 48 MHz protocol clock");
            Equal(16_000_000, (uint)scu.SourceFrequency(3), "the alternate oscillator is running at 16 MHz");
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            var frozen = bus.ReadDoubleWord(mcr) | networkingEnable;
            bus.WriteDoubleWord(mcr, frozen | moduleDisable);
            bus.WriteDoubleWord(control1, peripheralClock);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(control1, nominalTiming | peripheralClock);
            Equal(nominalTiming | peripheralClock, bus.ReadDoubleWord(control1), "CLKSRC selects the Fast Bus for nominal timing");
            bus.WriteDoubleWord(pnControl, timeout);
            bus.WriteDoubleWord(pnTiming, 2); // Two groups of 64 nominal bits.
            var normal = frozen & ~halt;
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(mcr, normal | doze);
            Equal(doze, bus.ReadDoubleWord(mcr) & doze, "CAN0 enters local Doze before counting MATCHTO");

            RunFor(127_999);
            Equal(0, bus.ReadDoubleWord(pnStatus) & timeout, "MATCHTO stays pending before 128 nominal Fast Bus bit times");
            RunFor(1);
            Equal(timeout, bus.ReadDoubleWord(pnStatus) & timeout, "MATCHTO expires at 128 us on the selected Fast Bus clock");
            Equal(0, bus.ReadDoubleWord(mcr) & doze, "the timeout exits local Doze");
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "the timeout asserts the wake IRQ");
            Console.WriteLine("IPK FlexCAN Pretended Networking Fast Bus timeout checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANReplayMoveIn(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var ecr = address + 0x1c;
            var status = address + 0x20;
            const uint halt = 1u << 28, receiving = 1u << 3, idle = 1u << 7;
            const uint gpioFunction = 1u << 8, rxEmpty = 4u << 24;
            var canFunction = (uint)instance.RxMuxFunction << 8;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, canFunction);
            var frozen = bus.ReadDoubleWord(address + ModuleConfiguration);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(ecr, 1u << 8);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
            WaitForBusIntegration();

            can.QueueReplayFrame("123#A5");
            RunFor(109_999); // 2 us arbitration and 54 bits through EOF.
            Equal(receiving, bus.ReadDoubleWord(status) & receiving, "RX is active until EOF");
            Equal(1u << 8, bus.ReadDoubleWord(ecr), "The receive error counter is still unchanged");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(status) & (receiving | idle), "EOF ends RX activity but the bus is still busy");
            Equal(0, bus.ReadDoubleWord(ecr), "Successful reception at EOF decrements the receive error counter");
            bus.WriteDoubleWord(instance.RxMuxRegister, gpioFunction);
            RunFor(1_999);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Mailbox remains pending before the second bit of intermission");
            RunFor(1);
            Equal(1u << 24, bus.ReadDoubleWord(mailbox) & (1u << 24), "Move-in starts at the second bit of intermission after a post-EOF remux");
            RunFor(ReplayMailboxCompletionMargin);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The mailbox flag follows the copy");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "The receive mailbox contains the replay payload");
            RunFor(3_999 - ReplayMailboxCompletionMargin);
            Equal(0, bus.ReadDoubleWord(status) & idle, "Move-in does not shorten the wire intermission");
            RunFor(1);
            Equal(idle, bus.ReadDoubleWord(status) & idle, "The bus returns to idle after three intermission bits");

            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(instance.RxMuxRegister, canFunction);
            can.QueueReplayFrame("123#A5");
            RunFor(40_000);
            Equal(receiving, bus.ReadDoubleWord(status) & receiving, "The next frame starts receiving through the CAN pad");
            bus.WriteDoubleWord(instance.RxMuxRegister, gpioFunction);
            Equal(0, bus.ReadDoubleWord(status) & (receiving | idle), "Losing the pad ends local reception while the peer is still transmitting");
            RunFor(40_000);
            bus.WriteDoubleWord(instance.RxMuxRegister, canFunction);
            RunFor(40_000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Restoring the pad before EOF cannot restore the incomplete reception");

            can.QueueReplayFrame("123#A5");
            RunFor(112_000 + ReplayMailboxCompletionMargin);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The next intact frame moves in after remux");
            RunFor(4_000 - ReplayMailboxCompletionMargin);

            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            can.QueueReplayFrame("123#A5");
            RunFor(109_000); // The peer is still transmitting the seventh EOF bit.
            Equal(0, bus.ReadDoubleWord(flags) & 1, "The receiver has validated the frame before mailbox move-in");
            bus.WriteDoubleWord(instance.RxMuxRegister, gpioFunction);
            RunFor(3_000 + ReplayMailboxCompletionMargin);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "Remux in EOF7 preserves the frame validated in EOF6");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "The validated frame retains its payload after remux");
            RunFor(4_000 - ReplayMailboxCompletionMargin);

            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, 0); // RX inactive while the destination is matched.
            bus.WriteDoubleWord(instance.RxMuxRegister, canFunction);
            can.QueueReplayFrame("123#A5");
            RunFor(111_000); // Between EOF and the second bit of intermission.
            bus.WriteDoubleWord(mailbox, rxEmpty);
            RunFor(9_000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "A mailbox armed after EOF cannot capture the previous frame");

            can.QueueReplayFrame("123#A5");
            RunFor(120_000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The newly armed mailbox captures the next frame");

            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            can.QueueReplayFrame("123#A5");
            RunFor(111_000);
            bus.WriteDoubleWord(mailbox, 0);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            RunFor(9_000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Inactivating the matched mailbox cancels move-in even if it is rearmed");
            Console.WriteLine("IPK FlexCAN replay move-in checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANReceiveMailboxBusy(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            const uint index = 34, mailboxFlag = 1u << (int)(index - 32);
            var mailbox = address + Mailbox0 + index * MailboxStride;
            var otherMailbox = mailbox + MailboxStride;
            var flags = address + InterruptFlag2;
            const uint otherFlag = mailboxFlag << 1, bothFlags = mailboxFlag | otherFlag;
            const uint halt = 1u << 28, fifo = 1u << 29, queue = 1u << 16, rejectFifo = 3u << 8;
            const uint busy = 1u << 24, codeMask = 0xfu << 24, empty = 4u << 24, full = 2u << 24, overrun = 6u << 24;
            const ulong moveInA5 = 110_000, moveIn5A = 112_000;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            StartFxosc(bus);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fifo | queue | rejectFifo | 0x3f;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01720004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x34, 8u << 24); // Firmware's 72-filter FIFO layout.
            bus.WriteDoubleWord(address + ReceiveIndividualMask + index * 4, 0x1c000000);
            bus.WriteDoubleWord(address + ReceiveIndividualMask + (index + 1) * 4, 0x1ffc0000);
            bus.WriteDoubleWord(address + InterruptMask2, bothFlags);
            bus.WriteDoubleWord(mailbox + 4, 0x4ffu << 18);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            can.QueueReplayFrame("456#A5");
            RunFor(moveInA5 - 1); // 2 us arbitration, 53 bits through EOF and one intermission bit.
            Equal(empty, bus.ReadDoubleWord(mailbox) & codeMask, "MB34 remains empty until move-in starts");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "MB34 has no pending interrupt before move-in");
            RunFor(1);
            Equal(busy, bus.ReadDoubleWord(mailbox) & busy, "MB34 exposes BUSY at the start of move-in");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "BUSY precedes IFLAG2");
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "BUSY precedes the mailbox IRQ");
            RunFor(5_000);
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "The BUSY read does not prevent publication");
            Equal(1, can.Mailbox32To47.IsSet ? 1u : 0u, "The published frame raises the MB34 IRQ");
            Equal(0xa5u, bus.ReadDoubleWord(mailbox + 8) >> 24, "MB34 receives the NM payload");
            bus.WriteDoubleWord(flags, mailboxFlag);

            can.QueueReplayFrame("456#5A");
            RunFor(moveIn5A);
            Equal(1, (uint)bus.ReadByte(mailbox + 3) & 1, "BUSY is visible to a byte read during overwrite");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "Overwriting still waits for move-in completion");
            RunFor(5_000); // Deliberately omit TIMER or a read of another C/S after BUSY.
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "Reading a busy FULL mailbox does not lock it");
            Equal(overrun, bus.ReadDoubleWord(mailbox) & codeMask, "The unserviced mailbox completes as OVERRUN");
            Equal(0x5au, bus.ReadDoubleWord(mailbox + 8) >> 24, "The completed overwrite publishes the new payload");
            bus.ReadDoubleWord(address + 8);
            bus.WriteDoubleWord(flags, mailboxFlag);

            can.QueueReplayFrame("456#A5");
            RunFor(moveInA5);
            Equal(busy, bus.ReadDoubleWord(mailbox) & busy, "The third frame starts another move-in");
            bus.WriteDoubleWord(mailbox, 0); // Inactivate the mailbox during the transfer.
            RunFor(5_000);
            Equal(0, bus.ReadDoubleWord(mailbox) & codeMask, "Inactivation clears BUSY and cancels the transfer");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "A cancelled move-in never asserts IFLAG2");

            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(otherMailbox + 4, 0x555u << 18);
            bus.WriteDoubleWord(otherMailbox, empty);
            can.QueueReplayFrame("555#11");
            RunFor(150_000);
            Equal(full, bus.ReadDoubleWord(otherMailbox) & codeMask, "Reading FULL locks the other mailbox");
            bus.WriteDoubleWord(flags, otherFlag);
            can.QueueReplayFrame("555#22");
            RunFor(150_000);
            Equal(0, bus.ReadDoubleWord(flags) & bothFlags, "The other move-in waits for the CPU lock");
            can.QueueReplayFrame("456#A5");
            RunFor(moveInA5);
            Equal(busy, bus.ReadDoubleWord(mailbox) & busy, "Reading MB34 while BUSY releases the earlier lock");
            Equal(0, bus.ReadDoubleWord(flags) & bothFlags, "An unlocked move-in waits for the active copy");
            RunFor(5_000);
            Equal(bothFlags, bus.ReadDoubleWord(flags) & bothFlags, "Both mailboxes finish after sharing the copy engine");
            Equal(0xa5u, bus.ReadDoubleWord(mailbox + 8) >> 24, "MB34 retains the first copy's payload");
            Equal(0x22u, bus.ReadDoubleWord(otherMailbox + 8) >> 24, "The unlocked mailbox retains its own payload");
            Console.WriteLine("IPK FlexCAN receive mailbox BUSY checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANGuestMailboxUnlockTiming(this IMachine machine)
            => CheckGuestMailboxUnlockTiming(machine, readNextMailbox: false);

        public static void CheckYuntuFlexCANGuestMailboxByteUnlock(this IMachine machine)
            => CheckGuestMailboxUnlockTiming(machine, readNextMailbox: true);

        private static void CheckGuestMailboxUnlockTiming(IMachine machine, bool readNextMailbox)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            const uint entry = 0x20001000, index = 34, flag = 1u << (int)(index - 32);
            const uint halt = 1u << 28, empty = 4u << 24, full = 2u << 24, codeMask = 0xfu << 24;
            const ulong control = Mailbox0 + index * MailboxStride, timer = 8;
            const ulong nextCode = control + MailboxStride + 3;
            const uint txInactive = 8u << 24;
            var mailbox = address + control;

            cpu.IsHalted = true;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            StartFxosc(bus);
            var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | halt | 0x3f;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01720004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(address + InterruptMask2, flag);
            bus.WriteDoubleWord(mailbox + 4, 0x721u << 18);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(mailbox + MailboxStride, txInactive);
            bus.WriteDoubleWord(address, frozen & ~halt);
            WaitForBusIntegration();

            // Replay the F195 request and flow control into the same RX mailbox.
            can.QueueReplayFrame("721#0322F19500000000");
            RunFor(300_000);
            Equal(flag, bus.ReadDoubleWord(address + InterruptFlag2) & flag, "MB34 holds the F195 request");
            can.QueueReplayFrame("721#30010A0000000000");
            // Arbitration, 119 bits through EOF and one intermission bit put move-in at 242 us.
            RunFor(238_000);
            var initialTimer = bus.ReadDoubleWord(address + timer);
            var unlock = readNextMailbox ? $"ldrb.n r6, [r0, #{nextCode - control}]" : $"ldr.n r6, [r1, #{timer}]";
            cpu.AssembleBlock(entry, $@"
movw r0, #{mailbox & 0xffff}
movt r0, #{mailbox >> 16}
movw r1, #{address & 0xffff}
movt r1, #{address >> 16}
movs r2, #{flag}
.rept 10
nop
.endr
ldr.n r3, [r0]
nop
str.n r2, [r1, #{InterruptFlag2}]
.rept 24
nop
.endr
ldr.n r4, [r0, #8]
ldr.n r5, [r1, #{InterruptFlag2}]
.rept 11
nop
.endr
{unlock}
nop
ldr.n r7, [r1, #{InterruptFlag2}]
nop
ldr.n r2, [r0]
ldr.n r1, [r0, #8]
wfi
b .");
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var reads = new List<(ulong Offset, ulong Time)>();
            var edges = new List<(ulong Time, bool High)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
            uint RecordRead(uint value, long offset)
            {
                if((ulong)offset is control or timer) reads.Add(((ulong)offset, machine.ClockSource.CurrentValue.Ticks - start));
                return value;
            }
            byte RecordByte(byte value, long offset)
            {
                reads.Add(((ulong)offset, machine.ClockSource.CurrentValue.Ticks - start));
                return value;
            }

            bus.SetHookAfterPeripheralRead<uint>(can, RecordRead);
            bus.SetHookAfterPeripheralRead<byte>(can, RecordByte);
            can.Mailbox32To47.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                RunFor(8_000);
            }
            finally
            {
                cpu.IsHalted = true;
                can.Mailbox32To47.RemoveStateChangedHook(RecordIRQ);
                bus.SetHookAfterPeripheralRead<byte>(can, null);
                bus.SetHookAfterPeripheralRead<uint>(can, null);
            }

            Equal(full, (uint)cpu.GetRegister(3).RawValue & codeMask, "the first C/S load locks the full mailbox");
            Equal(0x0322f195, (uint)cpu.GetRegister(4).RawValue, "flow control cannot overwrite the locked request");
            Equal(0, (uint)cpu.GetRegister(5).RawValue & flag, "W1C leaves IFLAG2 clear while MB34 is locked");
            if(readNextMailbox)
            {
                Equal(txInactive >> 24, (uint)cpu.GetRegister(6).RawValue, "the guest reads the inactive MB35 code byte");
            }
            else
            {
                Equal((initialTimer + 2) & 0xffff, (uint)cpu.GetRegister(6).RawValue, "TIMER advances two nominal bits before unlock");
            }
            Equal(flag, (uint)cpu.GetRegister(7).RawValue & flag, "the copy after unlock sets IFLAG2 again");
            Equal(full, (uint)cpu.GetRegister(2).RawValue & codeMask, "the serviced mailbox receives without overrun");
            Equal(0x30010a00, (uint)cpu.GetRegister(1).RawValue, "the guest sees flow control after unlock");
            var source = readNextMailbox ? "MB35 C/S byte" : "TIMER";
            if(reads.Count != 3 || reads[0] != (control, 1_500UL) || reads[1] != (readNextMailbox ? nextCode : timer, 5_500UL)
                || reads[2] != (control, 5_900UL))
            {
                throw new RecoverableException($"Expected C/S, {source} and C/S at 1500, 5500 and 5900 ns, got {string.Join(", ", reads)}");
            }
            if(edges.Count != 2 || edges[0] != (1_700UL, false) || !edges[1].High || edges[1].Time <= 5_500 || edges[1].Time > 5_700)
            {
                throw new RecoverableException($"MB34 IRQ must fall at W1C and rise after {source} before IFLAG2 is read, got {string.Join(", ", edges)}");
            }
            Console.WriteLine($"CAN0 guest C/S holds the F195 request until a read of {source} releases the pending flow control");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANReceiveMailboxIRQMask(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mask = address + InterruptMask2;
            var flags = address + InterruptFlag2;
            const uint index = 34, mailboxFlag = 1u << (int)(index - 32);
            var mailbox = address + Mailbox0 + index * MailboxStride;
            const uint halt = 1u << 28, fifo = 1u << 29, queue = 1u << 16, rejectFifo = 3u << 8;
            const uint busy = 1u << 24, empty = 4u << 24, full = 2u << 24, codeMask = 0xfu << 24;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            StartFxosc(bus);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fifo | queue | rejectFifo | 0x3f;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01720004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x34, 8u << 24); // Leave the original 72-filter layout before MB34.
            bus.WriteDoubleWord(address + ReceiveIndividualMask + index * 4, 0x1c000000);
            bus.WriteDoubleWord(mailbox + 4, 0x4ffu << 18);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(mask, mailboxFlag);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            can.QueueReplayFrame("456#A5");
            RunFor(150_000);
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "The first frame sets MB34 IFLAG2");
            Equal(1, can.Mailbox32To47.IsSet ? 1u : 0u, "The first frame asserts the enabled IRQ");
            Equal(full, bus.ReadDoubleWord(mailbox) & codeMask, "The driver's C/S read locks the first frame");
            bus.WriteDoubleWord(flags, mailboxFlag);
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "The driver's W1C lowers the IRQ while MB34 stays locked");

            can.QueueReplayFrame("456#5A");
            RunFor(150_000);
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "The second frame waits behind the first frame's lock");
            Equal(0xa5u, bus.ReadDoubleWord(mailbox + 8) >> 24, "The locked mailbox retains the first payload");
            bus.WriteDoubleWord(mask, 0);
            bus.ReadDoubleWord(address + 8); // The driver's TIMER read releases the lock.
            Equal(busy, bus.ReadDoubleWord(mailbox) & busy, "Unlocking MB34 starts the pending copy");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "The pending copy has not published its flag while BUSY");
            RunFor(ReplayMailboxCompletionMargin);
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "The second frame sets IFLAG2 despite the interrupt mask");
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "The second frame leaves the masked IRQ low");
            Equal(0x5au, bus.ReadDoubleWord(mailbox + 8) >> 24, "MB34 publishes the second payload");

            CheckIRQWrite(machine, can.Mailbox32To47, mask, mailboxFlag, asserted: true, "IMASK2");
            Equal(mailboxFlag, bus.ReadDoubleWord(mask), "The guest enables the MB34 interrupt only");
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "Unmasking exposes the second frame's stored flag");

            cpu.Reset();
            CheckIRQWrite(machine, can.Mailbox32To47, flags, mailboxFlag, asserted: false, "IFLAG2");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "The guest acknowledges the second frame with W1C");
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "The second W1C lowers the reasserted mailbox IRQ");
            CheckMailboxControlWrite(codeByte: false);
            CheckMailboxControlWrite(codeByte: true);
            Console.WriteLine("IPK FlexCAN MB34 deferred receive IRQ timing checked");
            Environment.ExitCode = 0;

            void CheckMailboxControlWrite(bool codeByte)
            {
                const uint txIndex = 24, active = 0x0c010000, id = 0x123, payload = 0xa5;
                const uint txFlag = 1u << (int)txIndex, inactiveWithDlc = 0x08010000;
                const uint vectors = 0x20000000, entry = 0x20000a00, stack = 0x20001000;
                const uint cpuMips = 10, instructionsBeforeWrite = 41, fromActivationToEof = 110_000;
                var txMailbox = address + Mailbox0 + txIndex * MailboxStride;
                var target = codeByte ? txMailbox + 3 : txMailbox;
                var activation = codeByte ? active >> 24 : active;
                var instruction = codeByte ? "strb" : "str";
                var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);

                cpu.Reset();
                bus.WriteDoubleWord(address + InterruptFlag1, txFlag);
                bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
                bus.WriteDoubleWord(txMailbox, inactiveWithDlc);
                bus.WriteDoubleWord(txMailbox + 4, id << 18);
                bus.WriteDoubleWord(txMailbox + 8, payload << 24);
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{target & 0xffff}
movt r0, #{target >> 16}
movw r1, #{activation & 0xffff}
movt r1, #{activation >> 16}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{instruction} r1, [r0]
wfi
b .");

                ulong? entryTime = null, frameTime = null;
                uint frames = 0;
                byte[] observedPayload = null;
                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordTransmission(CANMessageFrame frame)
                {
                    if(frame.Id == id)
                    {
                        frames++;
                        frameTime ??= machine.ClockSource.CurrentValue.Ticks;
                        observedPayload = frame.Data;
                    }
                }
                cpu.AddHook(entry, RecordEntry);
                can.FrameSent += RecordTransmission;
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(150_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(entry, RecordEntry);
                    can.FrameSent -= RecordTransmission;
                }

                Equal(1, frames, $"The guest {instruction} to C/S transmits one frame from MB24");
                Equal(1, (uint)observedPayload.Length, "The transmitted MB24 frame retains the programmed DLC");
                Equal(payload, observedPayload[0], "The transmitted MB24 frame retains the programmed payload");
                Equal(txFlag, bus.ReadDoubleWord(address + InterruptFlag1) & txFlag, "The transmission sets MB24 IFLAG1");
                const uint expectedDelay = 1000 * instructionsBeforeWrite / cpuMips + fromActivationToEof;
                if(native && frameTime - entryTime != expectedDelay)
                {
                    throw new RecoverableException($"The guest {instruction} C/S transmit deadline is {expectedDelay} ns after entry, observed {frameTime - entryTime} ns");
                }
            }
        }

        private static void CheckIRQWrite(IMachine machine, GPIO irq, ulong register, uint mailboxFlag, bool asserted, string name)
        {
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, stack = 0x20001000;
            const uint cpuMips = 10, instructionsBeforeWrite = 41;
            var entry = asserted ? 0x20000900u : 0x20000980u;
            var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);
            var lastPrefixInstruction = native ? "nop" : "b.n write_irq_register";
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = cpuMips;
            cpu.AssembleBlock(entry, $@"
movw r0, #{register & 0xffff}
movt r0, #{register >> 16}
movs r1, #{mailboxFlag}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
write_irq_register:
str r1, [r0]
wfi
b .");

            ulong? entryTime = null, interruptTime = null;
            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                entryTime ??= machine.ClockSource.CurrentValue.Ticks;
            }
            void RecordInterrupt(bool level)
            {
                if(level == asserted) interruptTime ??= machine.ClockSource.CurrentValue.Ticks;
            }
            cpu.AddHook(entry, RecordEntry);
            irq.AddStateChangedHook(RecordInterrupt);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                irq.RemoveStateChangedHook(RecordInterrupt);
                cpu.RemoveHook(entry, RecordEntry);
            }

            const uint expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
            var interruptDelay = interruptTime - entryTime;
            if(interruptDelay != expectedDelay)
            {
                throw new RecoverableException($"{name} changes the mailbox IRQ at the guest STR, expected {expectedDelay} ns after entry, got {interruptDelay} ns (entry={entryTime}, edge={interruptTime}, PC={cpu.PC})");
            }
        }

        public static void CheckYuntuFlexCANClassicReplayTimer(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, available = 1u << 5;
            const uint id = 0x123, timing = 0x01720004; // 16 Tq with prescaler 2, sample at 13 Tq, SJW 2 Tq.
            const ulong bitTime = 2_000;
            var bus = machine.SystemBus;
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var port = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var address = instance.BaseAddress;
            var timer = address + 8;
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            port.OnGPIO(instance.RxPin, true);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);

            Check(16_000_000, viaPad: true, boundary: bitTime, expected: 2);
            Check(16_000_000, viaPad: false, boundary: bitTime, expected: 2);
            // All samples still fit at this rate, but TIMER needs the 4 ns correction.
            Check(15_992_000, viaPad: false, boundary: 4 * bitTime, expected: 5);
            // SOF and ID start with 00010. At 15.76 MHz the falling edge at 8 us shortens
            // the fourth bit by 122 ns, within the 2 Tq jump width.
            Check(15_760_000, viaPad: false, boundary: 4 * bitTime, expected: 5);
            Check(15_760_000, viaPad: true, boundary: 4 * bitTime, expected: 5);
            // At 16 MHz this edge falls after Sync_Seg (125 ns) and extends the fifth bit.
            const ulong edgeDelay = 200;
            Check(16_000_000, viaPad: true, boundary: 5 * bitTime + edgeDelay, expected: 6, delay: edgeDelay);
            // At 15.92 MHz the second ID bit starts at 4021 ns. A falling edge in 0x523
            // brings it forward to 4000 ns, between the two external timer pulses.
            foreach(var viaPad in new[] { false, true })
            {
                CheckCapture(0x123, viaPad, expected: 2);
                CheckCapture(0x523, viaPad, expected: 1);
            }
            Console.WriteLine("CAN0 classic replay and PE4 synchronize TIMER at SOF and capture the FIFO timestamp");
            Environment.ExitCode = 0;

            void Configure(uint frequency, uint filter, bool external = false)
            {
                can.Reset();
                scu.SetFxoscBypassClockFrequency(frequency);
                bus.WriteDoubleWord(FxoscControl, 1);
                var frozen = bus.ReadDoubleWord(address) | fifoEnable;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, timing);
                if(external)
                {
                    const uint externalTick = 1u << 15;
                    bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | externalTick);
                }
                bus.WriteDoubleWord(address + LegacyFilter0, filter << 19);
                bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
                bus.WriteDoubleWord(address, frozen & ~halt);
                WaitForBusIntegration((32_000_000_000ul + frequency - 1) / frequency);
                RunFor(bitTime / 2);
                bus.WriteDoubleWord(timer, 0);
            }

            void CheckCapture(uint identifier, bool viaPad, uint expected)
            {
                Configure(15_920_000, identifier, external: true);
                machine.ScheduleAction(TimeInterval.FromNanoseconds(bitTime + 3999), _ => can.ExternalTimerTick());
                machine.ScheduleAction(TimeInterval.FromNanoseconds(bitTime + 4001), _ => can.ExternalTimerTick());
                Send(identifier, viaPad, 0);
                var source = $"{(viaPad ? "PE4" : "replay")} ID 0x{identifier:X3}";
                Equal(available, bus.ReadDoubleWord(address + InterruptFlag1), $"{source} delivers one FIFO entry");
                Equal(expected, bus.ReadDoubleWord(address + Mailbox0) & 0xffff, $"{source} samples the external timer at the local boundary");
                Equal(2, bus.ReadDoubleWord(timer), $"{source} counts both external pulses");
            }

            void Check(uint frequency, bool viaPad, ulong boundary, uint expected, ulong delay = 0)
            {
                Configure(frequency, id);
                // One tick precedes SOF during the replay arbitration slot. Give PE4 the same start time.
                uint before = uint.MaxValue, at = uint.MaxValue;
                machine.ScheduleAction(TimeInterval.FromNanoseconds(bitTime + boundary - 1), _ =>
                {
                    before = bus.ReadDoubleWord(timer);
                    // The PE4 edge that shortens the bit must run first at the same timestamp.
                    machine.ScheduleAction(TimeInterval.FromNanoseconds(1), __ => at = bus.ReadDoubleWord(timer));
                });
                Send(id, viaPad, delay);
                var source = viaPad ? $"PE4 at {frequency} Hz with {delay} ns delay" : $"replay at {frequency} Hz";
                Equal(expected - 1, before, $"{source} TIMER one ns before the bit boundary");
                Equal(expected, at, $"{source} TIMER at the bit boundary");
                Equal(available, bus.ReadDoubleWord(address + InterruptFlag1), $"{source} delivers one FIFO entry");
                Equal(3, bus.ReadDoubleWord(address + Mailbox0) & 0xffff, $"{source} captures TIMER at the second ID bit");
                Equal(0xa5000000, bus.ReadDoubleWord(address + Mailbox0 + 8), $"{source} FIFO payload");
            }

            void Send(uint identifier, bool viaPad, ulong delay)
            {
                var bits = YuntuCANWire.Classic(identifier, new byte[] { 0xa5 });
                if(viaPad)
                {
                    RunFor(bitTime);
                    if(delay != 0)
                    {
                        // The fourth bit is recessive, so splitting here introduces no extra edge.
                        YuntuCANWire.Send(machine, port, instance.RxPin, bits[..4]);
                        RunFor(delay);
                        YuntuCANWire.Send(machine, port, instance.RxPin, bits[4..]);
                    }
                    else
                    {
                        YuntuCANWire.Send(machine, port, instance.RxPin, bits);
                    }
                }
                else
                {
                    can.QueueReplayFrame($"{identifier:X3}#A5");
                    RunFor(((ulong)bits.Length + 1) * bitTime);
                }
                RunFor(3 * bitTime);
            }
        }

        public static void CheckYuntuFlexCANClassicReplaySampleWindow(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var status = address + 0x20;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, receiving = 1u << 3, rxEmpty = 4u << 24;
            const uint nominalTiming = 0x01720004; // 16 Tq, prescaler 2, sample point 81.25%, SJW 2 Tq.
            const uint lateSampling = 0x01390004; // 16 Tq, prescaler 2, sample point 87.5%, SJW 1 Tq.
            const uint tripleSampling = 1u << 7;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            CheckReceive(16_000_000, expected: true);
            CheckReceive(24_000_000, expected: false);
            CheckReceive(15_992_000, expected: true);
            CheckReceive(16_008_000, expected: true);
            // These offsets require synchronization before the last nominal sample.
            CheckReceive(15_920_000, expected: true);
            CheckReceive(16_096_000, expected: true, replay: "048E3456#0000000000000000", id: 0x048e3456, data: 0);
            // The final recessive run of this frame needs the larger programmed jump width.
            CheckReceive(15_760_000, expected: false, timing: nominalTiming & ~(3u << 22));
            CheckReceive(15_760_000, expected: true);
            // At 15.804 MHz the regular sample of bit 35 is dominant and the two preceding samples are recessive.
            CheckReceive(15_804_000, expected: false, timing: lateSampling, replay: "000#", id: 0, data: null);
            CheckReceive(15_804_000, expected: true, timing: lateSampling | tripleSampling, replay: "000#", id: 0, data: null);
            CheckReceive(15_780_000, expected: false, timing: lateSampling | tripleSampling, replay: "000#", id: 0, data: null);
            CheckReceive(16_000_000, expected: true, timing: lateSampling | tripleSampling, replay: "000#", id: 0, data: null);
            Console.WriteLine("IPK FlexCAN classic replay sampling window checked");
            Environment.ExitCode = 0;

            void CheckReceive(uint frequency, bool expected, uint timing = nominalTiming,
                string replay = "123#A5", uint id = 0x123, uint? data = 0xa5000000u)
            {
                var extended = replay.IndexOf('#') == 8;
                can.Reset();
                scu.SetFxoscBypassClockFrequency(frequency);
                bus.WriteDoubleWord(FxoscControl, 1);
                Equal(frequency, (uint)scu.SourceFrequency(3), "CAN protocol source is the programmed FXOSC bypass clock");
                var frozen = bus.ReadDoubleWord(mcr);
                bus.WriteDoubleWord(address + 4, timing);
                Equal(timing & tripleSampling, bus.ReadDoubleWord(address + 4) & tripleSampling, "CTRL1 selects the requested sampling mode");
                bus.WriteDoubleWord(address + 0x10, extended ? 0x1fffffffu : 0x1ffc0000u);
                bus.WriteDoubleWord(mailbox + 4, extended ? id : id << 18);
                bus.WriteDoubleWord(mailbox + 8, uint.MaxValue);
                bus.WriteDoubleWord(mailbox, rxEmpty | (extended ? 1u << 21 : 0));
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration((32_000_000_000ul + frequency - 1) / frequency);
                can.QueueReplayFrame(replay);
                RunFor(20_000);
                var sampling = (timing & tripleSampling) != 0 ? "triple" : "single";
                Equal(expected ? receiving : 0, bus.ReadDoubleWord(status) & receiving, $"RX activity with {sampling} sampling at {frequency} Hz");
                RunFor(extended ? 300_000ul : 110_000ul);
                Equal(expected ? 1u : 0, bus.ReadDoubleWord(flags) & 1, $"mailbox completion with {sampling} sampling at {frequency} Hz");
                if(expected)
                {
                    if(data is { } payload)
                    {
                        Equal(payload, bus.ReadDoubleWord(mailbox + 8), "the received payload matches the replay");
                    }
                    else
                    {
                        Equal(0, (bus.ReadDoubleWord(mailbox) >> 16) & 0xf, "the received frame has no data bytes");
                    }
                }
            }
        }

        public static void CheckYuntuFlexCANClassicReceiveProtocolErrors(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            const uint halt = 1u << 28, errorMask = 1u << 14, errorInterrupt = 1u << 1;
            const uint stuffError = 1u << 10, formError = 1u << 11, crcError = 1u << 12;
            const uint protocolErrors = (0x3fu << 10) | (1u << 20) | (1u << 21) | (0x37u << 26) | errorInterrupt;
            const uint receiveCodeMask = 15u << 24, rxEmpty = 4u << 24, rxFull = 2u << 24;
            const uint frameId = 0x123, oldData = 0xdeadbeef, transmitErrors = 3, initialReceiveErrors = 7;
            const uint listenOnly = 1u << 3, pullUp = 3, timing = 0x01320004; // 500 kbit/s at 16 MHz.
            const ulong errorFlagDuration = 6 * 2_000;
            var txPort = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var txMask = 1u << (instance.RxPin + 1);

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, ((uint)instance.RxMuxFunction << 8) | pullUp);
            StartFxosc(bus);
            var frozen = bus.ReadDoubleWord(mcr) & ~0x7fu;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, timing | errorMask);
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(ecr, (initialReceiveErrors << 8) | transmitErrors);
            bus.WriteDoubleWord(mailbox + 4, frameId << 18);
            bus.WriteDoubleWord(mailbox + 8, oldData);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(address + InterruptMask1, 1);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            // The CRC error flag waits through the ACK delimiter. Form and stuff errors
            // start their flags on the bit immediately following the sampled error.
            var txHigh = txPort.IsDrivingHigh(instance.RxPin + 1);
            var edges = 0u;
            txPort.OutputsChanged += ObserveTx;
            try
            {
                CheckError("crc", crcError, initialReceiveErrors + 1, 89_625, 96_000);
                CheckError("form", formError, initialReceiveErrors + 2, 91_625, 92_000);
                CheckError("stuff", stuffError, initialReceiveErrors + 3, 37_625, 38_000);
                SetListenOnly(true);
                CheckError("crc", crcError, initialReceiveErrors + 3, 89_625, 96_000, silent: true);
                CheckError("stuff", stuffError, initialReceiveErrors + 3, 37_625, 38_000, silent: true);
                SetListenOnly(false);
            }
            finally
            {
                txPort.OutputsChanged -= ObserveTx;
            }

            can.QueueReplayFrame("123#5A");
            RunFor(200_000);
            Equal(0, bus.ReadDoubleWord(esr) & protocolErrors, "the valid frame adds no protocol error");
            Equal(((initialReceiveErrors + 2) << 8) | transmitErrors, bus.ReadDoubleWord(ecr), "the valid frame decrements REC only");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "the valid frame reaches the receive mailbox");
            Equal(rxFull, bus.ReadDoubleWord(mailbox) & receiveCodeMask, "the valid frame fills the mailbox");
            Equal(0x5a, bus.ReadDoubleWord(mailbox + 8) >> 24, "the mailbox carries the valid payload");
            bus.ReadDoubleWord(address + 8); // Release the mailbox after reading C/S.
            Console.WriteLine("FlexCAN classic RX latches protocol errors and drops malformed frames");
            Environment.ExitCode = 0;

            void SetListenOnly(bool enabled)
            {
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, timing | errorMask | (enabled ? listenOnly : 0));
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
                Equal(enabled ? listenOnly : 0, bus.ReadDoubleWord(address + 4) & listenOnly, "CTRL1.LOM matches the receiver mode");
            }

            void ObserveTx(uint levels)
            {
                var high = (levels & txMask) != 0;
                if(high != txHigh) edges++;
                txHigh = high;
            }

            void CheckError(string error, uint detail, uint receiveErrors, ulong sampleNanoseconds, ulong flagStart, bool silent = false)
            {
                edges = 0;
                can.QueueReplayClassicReceiveError("123#A5", error);
                RunFor(sampleNanoseconds - 1);
                Equal(0, bus.ReadDoubleWord(esr) & protocolErrors, $"{error} stays clear until the receiver samples the bit");
                RunFor(1);
                Equal(detail | errorInterrupt, bus.ReadDoubleWord(esr) & protocolErrors, $"{error} sets its own detail and ERRINT");
                Equal(1, can.BusError.IsSet ? 1u : 0u, $"{error} asserts the bus error IRQ with ERRMSK set");
                Equal(errorInterrupt, bus.ReadDoubleWord(esr) & protocolErrors, $"reading ESR1 clears {error} detail but preserves ERRINT");
                bus.WriteDoubleWord(esr, 0);
                Equal(errorInterrupt, bus.ReadDoubleWord(esr) & protocolErrors, $"writing zero leaves the {error} interrupt pending");
                bus.WriteDoubleWord(esr, errorInterrupt);
                Equal(0, bus.ReadDoubleWord(esr) & protocolErrors, $"writing one clears the {error} interrupt");
                Equal(0, can.BusError.IsSet ? 1u : 0u, $"acknowledging {error} releases the bus error IRQ");
                Equal((receiveErrors << 8) | transmitErrors, bus.ReadDoubleWord(ecr), $"{error} error counters with LOM={silent}");
                Equal(0, bus.ReadDoubleWord(flags) & 1, $"{error} leaves the mailbox interrupt clear");
                Equal(rxEmpty, bus.ReadDoubleWord(mailbox) & receiveCodeMask, $"{error} leaves the mailbox empty");
                Equal(oldData, bus.ReadDoubleWord(mailbox + 8), $"{error} does not overwrite the mailbox data");
                bus.ReadDoubleWord(address + 8); // Release the mailbox after reading C/S.
                RunFor(flagStart - sampleNanoseconds - 1);
                Equal(0, edges, $"{error} leaves PE5 recessive until the error flag");
                RunFor(1);
                Equal(silent ? txMask : 0, txPort.ReadDoubleWord(0x10) & txMask, $"{error} first error bit on PE5 with LOM={silent}");
                RunFor(errorFlagDuration - 1);
                Equal(silent ? txMask : 0, txPort.ReadDoubleWord(0x10) & txMask, $"{error} sixth error bit on PE5 with LOM={silent}");
                RunFor(1);
                Equal(txMask, txPort.ReadDoubleWord(0x10) & txMask, $"{error} error delimiter starts recessive");
                RunFor(200_000 - flagStart - errorFlagDuration);
                Equal(silent ? 0u : 2u, edges, $"{error} TXD transitions through intermission with LOM={silent}");
            }
        }

        public static void CheckYuntuFlexCANFDProtocolException(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12, prexcen = 1u << 14, errorMask = 1u << 14;
            const uint synchronized = 1u << 18, formError = 1u << 11, errorInterrupt = 1u << 1;
            const uint protocolErrors = (0x3fu << 10) | (0x37u << 26) | (3u << 20) | errorInterrupt;
            const uint rxCodeMask = 0xfu << 24, rxEmpty = 4u << 24, rxFull = 2u << 24;
            const uint frameId = 0x123, receiveErrors = 7, transmitErrors = 3, oldData = 0xdeadbeef;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            StartFxosc(bus);
            foreach(var enableException in new[] { false, true })
            {
                can.Reset();
                var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fdEnable;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004 | errorMask);
                bus.WriteDoubleWord(address + 0x34, iso | (enableException ? prexcen : 0));
                bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s nominal.
                bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(ecr, (receiveErrors << 8) | transmitErrors);
                bus.WriteDoubleWord(mailbox + 4, frameId << 18);
                bus.WriteDoubleWord(mailbox + 8, oldData);
                bus.WriteDoubleWord(mailbox, rxEmpty);
                bus.WriteDoubleWord(address + InterruptMask1, 1);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
                Equal(synchronized, bus.ReadDoubleWord(esr) & synchronized, "CAN0 can receive before the reserved bit arrives");

                // Keep the virtual peer active well beyond the reserved bit when the receiver stays silent.
                RunFor(1_000);
                bus.WriteDoubleWord(address + 8, 0);
                can.QueueReplayFDReceiveError("123##4" + new string('0', 128), "reserved");
                RunFor(3_999);
                Equal(1, bus.ReadDoubleWord(address + 8), "A later protocol exception still synchronizes TIMER at SOF");
                RunFor(196_001);
                var status = bus.ReadDoubleWord(esr);
                var expectedErrors = enableException ? receiveErrors : receiveErrors + 1;
                Equal(enableException ? 0u : formError | errorInterrupt, status & protocolErrors,
                    "PREXCEN selects silent reintegration or a nominal form error");
                Equal(enableException ? 0u : synchronized, status & synchronized,
                    "The enabled exception leaves the receiver integrating while the peer continues");
                Equal((expectedErrors << 8) | transmitErrors, bus.ReadDoubleWord(ecr), "Only the form error increments ordinary REC");
                Equal(enableException ? 0u : 1u, can.BusError.IsSet ? 1u : 0u, "Only the form error asserts BusError");
                Equal(0, bus.ReadDoubleWord(flags) & 1, "Neither receiver mode accepts the reserved format into MB0");
                Equal(rxEmpty, bus.ReadDoubleWord(mailbox) & rxCodeMask, "MB0 stays empty after the reserved format");
                Equal(oldData, bus.ReadDoubleWord(mailbox + 8), "The rejected frame leaves mailbox data unchanged");
                bus.ReadDoubleWord(address + 8); // Release the mailbox after reading C/S.
                bus.WriteDoubleWord(esr, errorInterrupt);

                RunFor(3_000_000);
                Equal(synchronized, bus.ReadDoubleWord(esr) & synchronized, "CAN0 is synchronized after the peer and idle sequence");
                can.QueueReplayFrame("123##45A");
                RunFor(200_000);
                Equal(1, bus.ReadDoubleWord(flags) & 1, "The next valid FD frame reaches MB0");
                Equal(rxFull, bus.ReadDoubleWord(mailbox) & rxCodeMask, "The new FD frame fills MB0");
                Equal(0x5a, bus.ReadDoubleWord(mailbox + 8) >> 24, "The next valid frame supplies the expected byte");
                Equal(((expectedErrors - 1) << 8) | transmitErrors, bus.ReadDoubleWord(ecr), "Successful reception resumes the ordinary REC rules");
            }

            Console.WriteLine("FlexCAN FD protocol exception and reintegration checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANFDReceiveProtocolErrors(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl1 = address + 4;
            var ctrl2 = address + 0x34;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12;
            const uint nominalMask = 1u << 14, fastMask = 1u << 31;
            const uint nominalInterrupt = 1u << 1, fastInterrupt = 1u << 20;
            const uint nominalForm = 1u << 11, nominalCRC = 1u << 12;
            const uint fastStuff = 1u << 26, fastForm = 1u << 27, fastCRC = 1u << 28;
            const uint protocolErrors = (0x3fu << 10) | (0x37u << 26) | (1u << 21) | nominalInterrupt | fastInterrupt;
            const uint rxCodeMask = 0xfu << 24, rxEmpty = 4u << 24, rxFull = 2u << 24;
            const uint frameId = 0x123, oldData = 0xdeadbeef, transmitErrors = 3;
            var receiveErrors = 7u;
            var fastReceiveErrors = 0u;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            StartFxosc(bus);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fdEnable;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(ctrl1, 0x01320004);
            bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | iso);
            bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 2 Mbit/s data.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(ecr, (receiveErrors << 8) | transmitErrors);
            bus.WriteDoubleWord(mailbox + 4, frameId << 18);
            bus.WriteDoubleWord(mailbox + 8, oldData);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(address + InterruptMask1, 1);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            CheckError("stuff", fastStuff, switched: true, payload: "00", sampleNanoseconds: 41_125);
            CheckError("fixed-stuff", fastForm, switched: true, payload: "00", sampleNanoseconds: 43_125);
            CheckError("form", fastForm, switched: true, sampleNanoseconds: 56_125);
            CheckError("crc", fastCRC, switched: true, sampleNanoseconds: 56_125);
            CheckError("count", fastCRC, switched: true, sampleNanoseconds: 56_125);
            CheckError("crc", fastCRC, switched: true, payload: new string('0', 40)); // CRC-21.
            CheckError("fixed-stuff", nominalForm, switched: false);
            CheckError("crc", nominalCRC, switched: false);

            can.QueueReplayFrame("123##55A");
            RunFor(200_000);
            Equal(0, bus.ReadDoubleWord(esr) & protocolErrors, "the valid switched FD frame adds no protocol error");
            Equal(((fastReceiveErrors - 1) << 24) | ((receiveErrors - 1) << 8) | transmitErrors,
                bus.ReadDoubleWord(ecr), "the valid switched FD frame decrements both receive counters");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "the valid FD frame reaches the receive mailbox");
            Equal(0xc0000000 | rxFull, bus.ReadDoubleWord(mailbox) & (0xc0000000 | rxCodeMask),
                "the valid FD frame fills the mailbox with EDL and BRS set");
            Equal(0x5a, bus.ReadDoubleWord(mailbox + 8) >> 24, "the mailbox carries the valid FD payload");
            bus.ReadDoubleWord(address + 8); // Release the mailbox after reading C/S.
            Console.WriteLine("FlexCAN ISO FD RX separates nominal and fast protocol errors");
            Environment.ExitCode = 0;

            void CheckError(string error, uint detail, bool switched, string payload = "A5", ulong? sampleNanoseconds = null)
            {
                var frame = $"123##{(switched ? 5 : 4)}{payload}";
                var interrupt = switched ? fastInterrupt : nominalInterrupt;
                var otherInterrupt = switched ? nominalInterrupt : fastInterrupt;
                var description = $"FD {error} with BRS={(switched ? 1 : 0)}";
                SetErrorMasks(nominal: switched, fast: !switched);
                can.QueueReplayFDReceiveError(frame, error);
                if(sampleNanoseconds is { } sample)
                {
                    RunFor(sample - 1);
                    Equal(0, bus.ReadDoubleWord(esr) & protocolErrors, $"{description} stays clear before the sample");
                    RunFor(1);
                }
                else
                {
                    RunFor(200_000);
                }
                Equal(0, can.BusError.IsSet ? 1u : 0u, $"the other mask does not expose the pending {description} IRQ");
                Equal(detail | interrupt, bus.ReadDoubleWord(esr) & protocolErrors, $"{description} sets only its detail and interrupt");
                Equal(interrupt, bus.ReadDoubleWord(esr) & protocolErrors, $"reading ESR1 clears the {description} detail only");
                SetErrorMasks(nominal: !switched, fast: switched);
                Equal(1, can.BusError.IsSet ? 1u : 0u, $"the matching mask exposes the pending {description} IRQ");
                bus.WriteDoubleWord(esr, otherInterrupt);
                Equal(interrupt, bus.ReadDoubleWord(esr) & protocolErrors, $"acknowledging the other interrupt preserves {description}");
                bus.WriteDoubleWord(esr, interrupt);
                Equal(0, bus.ReadDoubleWord(esr) & protocolErrors, $"writing one clears the {description} interrupt");
                Equal(0, can.BusError.IsSet ? 1u : 0u, $"acknowledging {description} releases the bus error IRQ");

                receiveErrors++;
                if(switched)
                {
                    fastReceiveErrors++;
                }
                Equal((fastReceiveErrors << 24) | (receiveErrors << 8) | transmitErrors, bus.ReadDoubleWord(ecr),
                    $"{description} increments the applicable receive counters once and preserves the transmit counters");
                Equal(0, bus.ReadDoubleWord(flags) & 1, $"{description} leaves the mailbox interrupt clear");
                Equal(rxEmpty, bus.ReadDoubleWord(mailbox) & rxCodeMask, $"{description} leaves the mailbox empty");
                Equal(oldData, bus.ReadDoubleWord(mailbox + 8), $"{description} leaves the mailbox data intact");
                bus.ReadDoubleWord(address + 8); // Release the mailbox after reading C/S.
                if(sampleNanoseconds is { } detection)
                {
                    RunFor(200_000 - detection);
                }
            }

            void SetErrorMasks(bool nominal, bool fast)
            {
                bus.WriteDoubleWord(ctrl1, (bus.ReadDoubleWord(ctrl1) & ~nominalMask) | (nominal ? nominalMask : 0));
                bus.WriteDoubleWord(ctrl2, (bus.ReadDoubleWord(ctrl2) & ~fastMask) | (fast ? fastMask : 0));
            }
        }

        public static void CheckYuntuFlexCANFDReceiveRTRMask(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, fdEnable = 1u << 11;
            const uint compareArbitrationField = 1u << 16, storeRemoteRequests = 1u << 17, iso = 1u << 12;
            const uint standardIdMask = 0x7ffu << 18, compareRTR = 1u << 31, compareIDE = 1u << 30;
            const uint empty = 4u << 24, full = 2u << 24, codeMask = 15u << 24;
            const uint edl = 1u << 31, remote = 1u << 20;
            const uint id = 0x123;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(mcr) | fdEnable;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0x34, compareArbitrationField | storeRemoteRequests | iso);
            bus.WriteDoubleWord(address + 0x10, standardIdMask | compareIDE | compareRTR);
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox, empty | remote);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            can.QueueReplayFrame("123#A5");
            RunFor(200_000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "RTR rejects a Classical CAN data frame");
            can.QueueReplayFrame("123#R1");
            RunFor(200_000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "RTR accepts a Classical CAN remote frame");
            Equal(full | remote, bus.ReadDoubleWord(mailbox) & (codeMask | edl | remote), "Classical CAN reception stores RTR");
            bus.ReadDoubleWord(address + 8); // Release the mailbox read lock before rearming it.
            bus.WriteDoubleWord(mailbox, empty | remote);
            bus.WriteDoubleWord(flags, 1);

            can.QueueReplayFrame("124##4A5");
            can.QueueReplayFrame("048C0000##4A5");
            RunFor(400_000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "CAN FD still checks the masked identifier and IDE");
            can.QueueReplayFrame("123##4A5");
            RunFor(200_000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "CAN FD accepts the identifier regardless of the RTR comparison bit");
            Equal(full | edl, bus.ReadDoubleWord(mailbox) & (codeMask | edl | remote), "FD reception clears mailbox RTR");
            Equal(0xa5, bus.ReadDoubleWord(mailbox + 8) >> 24, "the matching FD payload reaches the mailbox");
            Console.WriteLine("IPK FlexCAN FD RTR mask checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANFDCollisions(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var mailbox = address + Mailbox0;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            var flags = address + InterruptFlag1;
            var fdctrl = address + 0xc00;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12, fastErrorMask = 1u << 31;
            const uint bte = 1u << 13, legacyTDCEnable = 1u << 15, enhancedTDCEnable = 1u << 31;
            const uint nominalError = 1u << 15, fastError = 1u << 31, fastInterrupt = 1u << 20, normalInterrupt = 1u << 1;
            const uint errorFlags = nominalError | fastError | fastInterrupt | normalInterrupt;
            const uint transmitting = 1u << 6;
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            CheckCollision(true, "123##525", 38_625, 74_000, 8u << 16 | 8, fastError | fastInterrupt);
            // The colliding data bit starts at 38,250 ns. Move its sample to either side of the primary sample.
            CheckCollision(true, "123##525", 38_375, 74_000, 8u << 16 | 8, fastError | fastInterrupt, delayOffset: 2);
            CheckCollision(true, "123##525", 38_688, 74_000, 8u << 16 | 8, fastError | fastInterrupt,
                delayOffset: 7, enhancedTiming: true);
            // With late SSP the replay also detects its own mismatch before either flag starts at 39,500 ns.
            CheckCollision(true, "123##565", 38_688, 73_500, 8u << 16 | 8, fastError | fastInterrupt,
                delayOffset: 7, enhancedTiming: true);
            // Once the replay has returned to nominal timing its next data bits no longer drive the bus.
            CheckCollision(true, "123##5C5", 40_875, 75_500, 8u << 16 | 8, fastError | fastInterrupt, delayOffset: 2);
            CheckCollision(true, "123##5E5", 39_625, 74_000, 8u << 16 | 8, fastError | fastInterrupt);
            CheckCollision(false, "123##425", 49_625, 88_000, 8, nominalError | normalInterrupt, delayOffset: 2);
            // A dominant BRS keeps the bus nominal. The other transmitter detects the mismatch at BRS.
            CheckCollision(true, "123##4A5", 35_625, 78_000, 8, nominalError | normalInterrupt);
            CheckCollision(false, "123##5A5", 43_625, 78_000, 8, nominalError | normalInterrupt);
            CheckCollision(true, "123##5A5", 43_625, 78_000, 8, nominalError | normalInterrupt, allowBRS: false);
            CheckCollision(true, "123##4A5", 35_625, 160_000, 136, nominalError | normalInterrupt, initialTEC: 128);
            // An ESI mismatch with a passive guest lets the active replay finish and requires suspend transmission.
            CheckCollision(true, "123##5A5", 36_125, 96_500, 8u << 16 | 136, fastError | fastInterrupt, initialTEC: 128);

            // A gateway can transmit recessive ESI while its own fault state remains active.
            Arm(true, initialTEC: 0, forceESI: true);
            can.QueueReplayFrame("123##5A5");
            RunFor(36_124);
            Equal(0, bus.ReadDoubleWord(ecr), "The configured ESI has not been sampled yet");
            RunFor(1);
            Equal(8u << 16 | 8, bus.ReadDoubleWord(ecr), "Recessive mailbox ESI creates a fast bit error against dominant ESI");
            Equal(fastError | fastInterrupt, bus.ReadDoubleWord(esr) & (errorFlags | (3u << 4)),
                "Forcing the wire ESI leaves the controller error active");
            RunFor(85_000 - 36_125);
            Equal(transmitting, bus.ReadDoubleWord(esr) & transmitting,
                "The dominant error flag terminates the peer frame and permits an earlier retry than an error-passive guest");
            RunFor(200_000);
            Equal(1, (uint)sent.Count, "The gateway retransmits after the active error flag");

            // With the same payload, the faster transmitter reaches the recessive DLC bit first.
            CheckCollision(true, "123##5A5", 40_625, 75_000, 8u << 16 | 8, fastError | fastInterrupt,
                dataTiming: 0x00100c21); // Guest at 1 Mbit/s, replay at 2 Mbit/s.
            CheckCollision(true, "123##5A5", 36_875, 72_500, 8u << 16 | 8, fastError | fastInterrupt,
                dataTiming: 0x00000020); // Guest at 4 Mbit/s, replay at 2 Mbit/s.
            CheckCollision(true, "123##5A5", 36_625, 96_500, 8u << 16 | 136, fastError | fastInterrupt,
                initialTEC: 128, dataTiming: 0x00100c21);
            // The last payload bit conflicts. The replay transmitter next sees the error on its first fixed CRC stuff bit.
            var lastBitPeer = new byte[64];
            Array.Fill(lastBitPeer, (byte)0xa5);
            lastBitPeer[^1] = 0xa4;
            CheckCollision(true, $"001ABCDE##5{Convert.ToHexString(lastBitPeer)}", 334_625, 369_500,
                8u << 16 | 8, fastError | fastInterrupt, extended: true);

            Arm(true, initialTEC: 0);
            can.QueueReplayFrame("123##7A5");
            RunFor(74_499);
            Equal(0, (uint)sent.Count, "recessive ESI from the passive replay peer does not change the active guest's frame");
            RunFor(1);
            Equal(1, (uint)sent.Count, "the guest finishes despite the passive peer's recessive error flag");
            Equal(0, bus.ReadDoubleWord(ecr), "the active guest's counters are unchanged");
            RunFor(6000); // Let the preceding frame's three nominal intermission bits finish.

            Arm(true, initialTEC: 0, dataTiming: 0x00100c21);
            can.QueueReplayFrame("123##7A5");
            RunFor(94_999);
            Equal(0, (uint)sent.Count, "the passive replay peer yields while the guest continues at 1 Mbit/s");
            RunFor(1);
            Equal(1, (uint)sent.Count, "the guest reaches EOF at its own data rate");
            Equal(0, bus.ReadDoubleWord(ecr), "the faster passive peer leaves the guest's counters unchanged");
            RunFor(6000);

            Arm(false, initialTEC: 0);
            can.QueueReplayFrame("123##7A5");
            RunFor(137_999);
            Equal(0, (uint)sent.Count, "the dominant BRS keeps the guest on the nominal timing");
            RunFor(1);
            Equal(1, (uint)sent.Count, "a passive replay node yields at BRS and the guest reaches EOF");
            Equal(0, bus.ReadDoubleWord(ecr), "the passive flag does not cause an error in the guest");
            Console.WriteLine("IPK FlexCAN simultaneous FD data collision checks passed");
            Environment.ExitCode = 0;

            void Arm(bool brs, uint initialTEC, bool extended = false, bool allowBRS = true, uint dataTiming = 0x00000c21,
                bool forceESI = false, uint delayOffset = 0, bool enhancedTiming = false)
            {
                can.Reset();
                sent.Clear();
                can.SetHostAck(true);
                var frozen = bus.ReadDoubleWord(mcr) | fdEnable;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 1u << 14); // ERRMSK.
                bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | iso | fastErrorMask);
                bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s, nominal tail 375 ns.
                bus.WriteDoubleWord(address + 0xc04, dataTiming); // Default: 2 Mbit/s, fast tail 125 ns.
                var legacyDelay = delayOffset != 0 && !enhancedTiming ? legacyTDCEnable | (delayOffset << 8) : 0;
                bus.WriteDoubleWord(fdctrl, (allowBRS ? 1u << 31 : 0) | (extended ? 3u << 16 : 0) | legacyDelay);
                if(enhancedTiming)
                {
                    bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | bte);
                    bus.WriteDoubleWord(address + 0xbf0, 1); // Nominal prescaler 2, data prescaler 1.
                    bus.WriteDoubleWord(address + 0xbf4, 0x0040200b); // 16 nominal quanta, nominal tail 375 ns.
                    bus.WriteDoubleWord(address + 0xbf8, 0x00401004); // 8 data quanta, fast tail 125 ns.
                    bus.WriteDoubleWord(address + 0xbfc, enhancedTDCEnable | (delayOffset << 16));
                }
                bus.WriteDoubleWord(ecr, initialTEC);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
                bus.WriteDoubleWord(mailbox + 4, extended ? 0x1abcdeu : 0x123u << 18);
                for(var offset = 0u; offset < (extended ? 64 : 1); offset += sizeof(uint))
                {
                    bus.WriteDoubleWord(mailbox + 8 + offset, 0xa5a5a5a5);
                }
                var format = extended ? (1u << 21) | (15u << 16) : 1u << 16;
                bus.WriteDoubleWord(mailbox, 0x8c000000 | format | (brs ? 1u << 30 : 0) | (forceESI ? 1u << 29 : 0));
            }

            void CheckCollision(bool brs, string host, ulong errorTime, ulong retryTime, uint expectedCounters,
                uint expectedError, uint initialTEC = 0, bool extended = false, bool allowBRS = true, uint dataTiming = 0x00000c21,
                uint delayOffset = 0, bool enhancedTiming = false)
            {
                Arm(brs, initialTEC, extended, allowBRS, dataTiming, delayOffset: delayOffset, enhancedTiming: enhancedTiming);
                can.QueueReplayFrame(host);
                RunFor(errorTime - 1);
                Equal(initialTEC, bus.ReadDoubleWord(ecr), "the transmitters have not sampled a conflicting bit yet");
                Equal(0, bus.ReadDoubleWord(esr) & errorFlags, "no error flags before the conflicting sample");
                RunFor(1);
                Equal(expectedCounters, bus.ReadDoubleWord(ecr), "the bit error increments the appropriate counters");
                Equal(expectedError, bus.ReadDoubleWord(esr) & errorFlags, "the recorded error belongs to the bit's phase");
                Equal(1, can.BusError.IsSet ? 1u : 0u, "the phase-specific error mask asserts the IRQ");
                Equal(0, bus.ReadDoubleWord(flags) & 1, "the collision leaves the transmit mailbox pending");
                Equal(0, (uint)sent.Count, "a collided frame does not complete");
                RunFor(retryTime - errorTime - 1);
                Equal(0, bus.ReadDoubleWord(esr) & transmitting, "the mailbox waits until the line and transmitter are ready");
                RunFor(1);
                Equal(transmitting, bus.ReadDoubleWord(esr) & transmitting, "the retry starts on the expected nominal bit");
                RunFor(extended ? 650_000u : 200_000u);
                Equal(1, (uint)sent.Count, "the controller retries the original FD frame");
                Equal(brs && allowBRS ? 1u : 0u, sent[0].BitRateSwitch ? 1u : 0u, "the retry uses the effective guest BRS");
                Equal(0xa5, sent[0].Data[^1], "the retry retains the guest payload");
                Equal(extended ? 64u : 1u, (uint)sent[0].Data.Length, "the retry retains the original payload length");
                Equal(1, bus.ReadDoubleWord(flags) & 1, "the retry completes the original mailbox");
            }
        }

        public static void CheckYuntuFlexCANFractionalProtocolClockLoopback(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong clockSource = 0x4007c000, dividers = clockSource + 4;
            const ulong clockStatus = clockSource + 8, pllControl = clockSource + 0x20;
            const uint pllSource = 1, pllLock = 1u << 5;
            const uint moduleDisable = 1u << 31, halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12;
            const uint loopback = 1u << 12, peripheralClock = 1u << 13;
            const uint initialTimer = 0x2000, id = 0x4ab, txData = 0xcc090000, rxEmpty = 4u << 24;
            const ulong timestamp = 3520, completion = 102_520, clockChangeAt = 1759, dividedCompletion = 152_901;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mcr = address + ModuleConfiguration;
            var timer = address + 8;
            var rx = address + Mailbox0;
            var tx = rx + 0x200; // MB32 starts region 1.
            var rxFlags = address + InterruptFlag1;
            var txFlags = address + InterruptFlag2;

            bus.WriteDoubleWord(dividers, 0x101); // CORE /1, FAST /2, SLOW /2.
            bus.WriteDoubleWord(pllControl, 0x00180a11); // FIRC 96 MHz * 25 / (2 * 11).
            bus.WriteDoubleWord(clockSource, pllSource);
            RunFor(600_000);
            Equal(pllSource | pllLock, bus.ReadDoubleWord(clockStatus) & (3u | pllLock), "PLL is locked and selected");

            bus.WriteDoubleWord(clock, ClockEnable);
            var frozen = bus.ReadDoubleWord(mcr) | fdEnable | 0x3f;
            bus.WriteDoubleWord(mcr, frozen | moduleDisable);
            bus.WriteDoubleWord(address + 4, peripheralClock);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, peripheralClock | loopback);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | iso);
            bus.WriteDoubleWord(address + 0x50, 0x80a010c2); // 16 quanta * prescaler 6.
            bus.WriteDoubleWord(address + 0xc00, 0x80080000); // FDRATE and 16-byte payloads in region 1.
            bus.WriteDoubleWord(address + 0xc04, 0x00200c21); // 8 quanta * prescaler 3.
            bus.WriteDoubleWord(address + 0x10, 0x1c000000); // Match 0x400–0x4ff.
            bus.WriteDoubleWord(rx + 4, 0x4ffu << 18);
            bus.WriteDoubleWord(rx, rxEmpty);
            bus.WriteDoubleWord(tx + 4, id << 18);
            for(var offset = 8ul; offset < 20; offset += 4)
            {
                bus.WriteDoubleWord(tx + offset, 0xa5a5a5a5);
            }
            bus.WriteDoubleWord(timer, initialTimer);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            bus.WriteDoubleWord(tx, txData);

            // The divided Fast Bus supplies 600,000,000/11 Hz. Clock gating suspends both pending deadlines.
            RunFor(clockChangeAt);
            bus.WriteDoubleWord(clock, 0);
            RunFor(120_000);
            Equal(0, (bus.ReadDoubleWord(rxFlags) | bus.ReadDoubleWord(txFlags)) & 1, "the gated loopback frame cannot finish");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(timestamp - clockChangeAt);
            bus.WriteDoubleWord(timer, 0x7000); // The second-bit timestamp already latched at 3520 active ns.

            // The complete FD frame uses 5592 PE cycles, exactly 102520 active nanoseconds.
            RunFor(completion - timestamp - 1);
            Equal(0, (bus.ReadDoubleWord(rxFlags) | bus.ReadDoubleWord(txFlags)) & 1, "loopback EOF is pending one nanosecond before the deadline");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(txFlags) & 1, "loopback TX completes at the exact fractional-clock EOF");
            Equal(1, bus.ReadDoubleWord(rxFlags) & 1, "loopback RX completes at the same EOF");
            Equal(initialTimer + 2, bus.ReadDoubleWord(tx) & 0xffff, "the header timestamp precedes the timer rewrite");
            Equal(initialTimer + 2, bus.ReadDoubleWord(rx) & 0xffff, "the received frame shares the same header timestamp");
            Equal(0xa5a5a5a5, bus.ReadDoubleWord(rx + 8), "internal RX keeps the transmitted payload");

            RunFor(5281); // Pass the three nominal bits of intermission.
            bus.ReadDoubleWord(timer); // Unlock the receive mailbox after reading its control word.
            bus.WriteDoubleWord(rxFlags, 1);
            bus.WriteDoubleWord(txFlags, 1);
            bus.WriteDoubleWord(rx + 4, 0x4ffu << 18);
            bus.WriteDoubleWord(rx, rxEmpty);
            bus.WriteDoubleWord(tx, txData);
            RunFor(clockChangeAt);
            bus.WriteDoubleWord(dividers, 0x201); // Change FAST from /2 to /3 with a fractional PE cycle in progress.

            // 1759 ns at FAST /2 plus the remaining part of 5592 PE cycles at FAST /3 ends at 152900.5 ns.
            RunFor(dividedCompletion - clockChangeAt - 1);
            Equal(0, (bus.ReadDoubleWord(rxFlags) | bus.ReadDoubleWord(txFlags)) & 1, "loopback EOF remains pending before the adjusted deadline");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(txFlags) & 1, "loopback TX retains fractional progress across the divider change");
            Equal(1, bus.ReadDoubleWord(rxFlags) & 1, "loopback RX completes at the adjusted EOF");
            Console.WriteLine("IPK FlexCAN loopback retains exact protocol clock deadlines");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANLoopbackReceiveErrorCounter(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var counter = address + 0x1c;
            var flags = address + InterruptFlag1;
            var transmit = address + Mailbox0;
            var receive = transmit + MailboxStride;
            const uint halt = 1u << 28, loopback = 1u << 12, originalCounters = 0x0503;
            const uint frameId = 0x123, rxEmpty = 4u << 24, txData = 0x0c010000;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            CheckReception(frameId, expectedFlags: 3);
            CheckReception(0x456, expectedFlags: 1);
            Console.WriteLine("IPK FlexCAN loopback receive error counter checked");
            Environment.ExitCode = 0;

            void CheckReception(uint mailboxId, uint expectedFlags)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(mcr);
                bus.WriteDoubleWord(address + 4, 0x01320004 | loopback); // 500 kbit/s at 16 MHz.
                bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(counter, originalCounters);
                bus.WriteDoubleWord(receive + 4, mailboxId << 18);
                bus.WriteDoubleWord(receive, rxEmpty);
                bus.WriteDoubleWord(transmit + 4, frameId << 18);
                bus.WriteDoubleWord(transmit + 8, 0xa5000000);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                bus.WriteDoubleWord(transmit, txData);

                RunFor(20_000);
                Equal(originalCounters, bus.ReadDoubleWord(counter), "the frame in flight has not changed the error counters");
                RunFor(180_000);
                Equal(expectedFlags, bus.ReadDoubleWord(flags) & 3, "mailbox flags follow TX completion and RX filtering");
                Equal(0x0402, bus.ReadDoubleWord(counter), "successful loopback decrements both error counters");
            }
        }

        public static void CheckYuntuFlexCANFaultConfinement(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var ctrl1 = instance.BaseAddress + 4;
            var ecr = instance.BaseAddress + 0x1c;
            var esr = instance.BaseAddress + 0x20;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint softReset = 1u << 25, listenOnly = 1u << 3;
            const uint faultMask = 3u << 4, passive = 1u << 4, halfMegabit = 0x01320004;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            var frozen = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(ctrl1, halfMegabit);
            bus.WriteDoubleWord(ecr, 128);
            Equal(128, bus.ReadDoubleWord(ecr), "the CPU write updates TXERRCNT in Freeze");
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "FLTCONF still reports the old state at the CPU write");
            RunFor(1999);
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "the new counter takes one nominal bit to propagate");
            RunFor(1);
            Equal(passive, bus.ReadDoubleWord(esr) & faultMask, "the programmed TXERRCNT reaches FLTCONF");

            bus.WriteDoubleWord(ctrl1, halfMegabit | listenOnly);
            bus.WriteDoubleWord(ecr, 0);
            RunFor(6000);
            Equal(passive, bus.ReadDoubleWord(esr) & faultMask, "LOM independently keeps FLTCONF Error Passive");
            bus.WriteDoubleWord(mcr, frozen | softReset);
            RunFor(100);
            Equal(0, bus.ReadDoubleWord(mcr) & softReset, "the soft-reset handshake has completed");
            Equal(listenOnly, bus.ReadDoubleWord(ctrl1) & listenOnly, "the reset retains LOM");
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "FLTCONF is reset even though LOM survives");
            RunFor(1000);
            bus.WriteDoubleWord(clock, 0);
            RunFor(20_000);
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "a stopped protocol clock cannot restore Error Passive");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(900);
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "the gate preserves the unfinished bit");
            RunFor(100);
            Equal(passive, bus.ReadDoubleWord(esr) & faultMask, "the remaining bit time restores Error Passive");

            bus.WriteDoubleWord(ctrl1, halfMegabit);
            Equal(passive, bus.ReadDoubleWord(esr) & faultMask, "clearing LOM also waits for propagation");
            RunFor(2000);
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "with LOM clear and counters reset the controller is Error Active");

            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000400, result = 0x20000800;
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            bus.WriteDoubleWord(result, uint.MaxValue);
            bus.WriteDoubleWord(result + 4, uint.MaxValue);
            cpu.AssembleBlock(code, $@"
ldr r0, ={ecr}
ldr r1, ={result}
movs r2, #128
.rept 230
nop
.endr
str r2, [r0]
ldr r3, [r0, #4]
str r3, [r1]
.rept 210
nop
.endr
ldr r3, [r0, #4]
str r3, [r1, #4]
b .
");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            Equal(0, bus.ReadDoubleWord(result) & faultMask, "the guest observes Error Active immediately after its ECR write");
            Equal(passive, bus.ReadDoubleWord(result + 4) & faultMask, "the guest sees Error Passive one bit later in straight-line code");

            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            const uint halt = 1u << 28, warningEnable = 1u << 21, warningMasks = 3u << 10, warningFlags = 3u << 16;
            const uint warningThreshold = 96;
            can.Reset();
            var warningFreeze = frozen | warningEnable;
            bus.WriteDoubleWord(mcr, warningFreeze);
            bus.WriteDoubleWord(ctrl1, halfMegabit | warningMasks);
            bus.WriteDoubleWord(ecr, (warningThreshold << 8) | warningThreshold);
            bus.WriteDoubleWord(mcr, warningFreeze & ~halt);
            Equal(warningFlags, bus.ReadDoubleWord(esr) & warningFlags, "both counters crossing 96 latch their warning flags");
            Equal(1, can.ErrorWarning.IsSet ? 1u : 0u, "the enabled warnings assert their shared IRQ");

            bus.WriteDoubleWord(mcr, warningFreeze);
            bus.WriteDoubleWord(mcr, frozen);
            Equal(0, bus.ReadDoubleWord(esr) & warningFlags, "WRNEN clear hides the warning flags");
            Equal(0, can.ErrorWarning.IsSet ? 1u : 0u, "WRNEN clear lowers the warning IRQ");
            bus.WriteDoubleWord(esr, warningFlags);
            bus.WriteDoubleWord(mcr, warningFreeze);
            Equal(warningFlags, bus.ReadDoubleWord(esr) & warningFlags, "W1C while WRNEN is clear does not acknowledge latched warnings");
            Equal(1, can.ErrorWarning.IsSet ? 1u : 0u, "re-enabling WRNEN restores the shared warning IRQ");

            bus.WriteDoubleWord(ctrl1, halfMegabit);
            Equal(0, can.ErrorWarning.IsSet ? 1u : 0u, "clearing the IRQ masks lowers the warning IRQ");
            bus.WriteDoubleWord(esr, warningFlags);
            Equal(0, bus.ReadDoubleWord(esr) & warningFlags, "IRQ masks do not block W1C when WRNEN is enabled");

            const ulong clockSource = 0x4007c000, clockDividers = 0x4007c004, clockStatus = 0x4007c008, pllControl = 0x4007c020;
            const uint pllSource = 1, pllLock = 1u << 5, moduleDisable = 1u << 31, peripheralClock = 1u << 13;
            const uint nominalTiming = 0x04320000; // Five PE cycles per quantum, twelve quanta per bit.
            can.Reset();
            bus.WriteDoubleWord(clockDividers, 0x101); // Core /1, Fast Bus /2, Slow Bus /2.
            bus.WriteDoubleWord(pllControl, 0x00180a11); // FIRC 96 MHz × 25 / (2 × 11).
            bus.WriteDoubleWord(clockSource, pllSource);
            RunFor(600_000);
            Equal(pllLock | pllSource, bus.ReadDoubleWord(clockStatus) & (pllLock | 3u), "the fractional PLL drives the system clock");
            var fractionalFreeze = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mcr, fractionalFreeze | moduleDisable);
            bus.WriteDoubleWord(ctrl1, peripheralClock);
            bus.WriteDoubleWord(mcr, fractionalFreeze);
            bus.WriteDoubleWord(ctrl1, nominalTiming | peripheralClock);
            Equal(nominalTiming | peripheralClock, bus.ReadDoubleWord(ctrl1), "CAN0 uses the divided Fast Bus clock in Freeze");
            bus.WriteDoubleWord(ecr, 128);
            RunFor(1_099);
            Equal(0, bus.ReadDoubleWord(esr) & faultMask, "FLTCONF is unchanged one nanosecond before the fractional-clock bit boundary");
            RunFor(1);
            Equal(passive, bus.ReadDoubleWord(esr) & faultMask, "FLTCONF updates after 60 PE cycles at exactly 1100 ns");
            Console.WriteLine("IPK FlexCAN fault confinement checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANSoftReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var instance = Instances[0];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var mask = instance.BaseAddress + InterruptMask1;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint softReset = 1u << 25, freezeAck = 1u << 24;
            const uint clockOff = 0x1810;
            const uint vectors = 0x20000000, code = 0x20000400, result = 0x20000600;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            var frozen = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mask, 1);
            bus.WriteDoubleWord(mcr, frozen | softReset);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "SOFTRST is visible immediately");
            Equal(1, bus.ReadDoubleWord(mask), "the interrupt mask has not reset yet");
            RunFor(30);
            bus.WriteDoubleWord(mcr, frozen);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "writing zero cannot clear a pending handshake");
            bus.WriteDoubleWord(mcr, frozen | softReset);
            RunFor(36);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "the acknowledgement still has to reach the host clock domain");
            RunFor(30);
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & (freezeAck | softReset), "the request clears after acknowledgement without leaving Freeze");
            Equal(0, bus.ReadDoubleWord(mask), "reset effects are visible when SOFTRST clears");

            bus.WriteDoubleWord(mask, 1);
            bus.WriteDoubleWord(mcr, frozen | softReset);
            RunFor(25);
            bus.WriteDoubleWord(clock, 0);
            RunFor(10_000);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "reset cannot complete while the IPC clock is gated");
            Equal(1, bus.ReadDoubleWord(mask), "gating preserves the unfinished reset");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(65);
            Equal(0, bus.ReadDoubleWord(mcr) & softReset, "reset resumes with the remaining cycles after ungating");

            bus.WriteDoubleWord(FxoscControl, clockOff);
            bus.WriteDoubleWord(mask, 1);
            bus.WriteDoubleWord(mcr, frozen | softReset);
            RunFor(10_000);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "the request waits for the protocol clock");
            bus.WriteDoubleWord(FxoscControl, FxoscEnableInActive);
            RunFor(FxoscStartupNanoseconds - 1);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "reset waits for the crystal to finish starting");
            RunFor(101);
            Equal(0, bus.ReadDoubleWord(mcr) & softReset, "the valid FXOSC lets the request complete");
            Equal(0, bus.ReadDoubleWord(mask), "the resumed reset clears the interrupt mask");

            bus.WriteDoubleWord(FxoscControl, clockOff);
            bus.WriteDoubleWord(mask, 1);
            bus.WriteDoubleWord(mcr, frozen | softReset);
            RunFor(10_000);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "the request is pending before IPC reset");
            bus.WriteDoubleWord(clock, ClockEnable | 2u);
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(0, bus.ReadDoubleWord(mcr) & softReset, "IPC reset cancels the pending handshake");
            bus.WriteDoubleWord(mask, 1);
            StartFxosc(bus);
            RunFor(10_000);
            Equal(1, bus.ReadDoubleWord(mask), "the canceled handshake cannot reset the reconfigured peripheral");

            bus.WriteDoubleWord(vectors, 0x20002000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.AssembleBlock(code, $@"
ldr r0, ={mcr}
ldr r1, ={softReset}
ldr r2, [r0]
orr r2, r2, r1
ldr r3, ={result}
str r2, [r0]
ldr r2, [r0]
str r2, [r3]
poll:
ldr r2, [r0]
tst r2, r1
bne poll
ldr r2, [r0, #{InterruptMask1}]
str r2, [r3, #4]
movs r2, #1
str r2, [r3, #8]
b .
");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            Equal(1, bus.ReadDoubleWord(result + 8), $"the guest polling loop finishes (PC {cpu.PC}, MCR 0x{bus.ReadDoubleWord(mcr):x})");
            Equal(softReset, bus.ReadDoubleWord(result) & softReset, "a guest load immediately after the store sees SOFTRST");
            Equal(0, bus.ReadDoubleWord(result + 4), "the guest reads reset registers after leaving its polling loop");

            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var esr = instance.BaseAddress + 0x20;
            var flags = instance.BaseAddress + InterruptFlag1;
            var mailbox = instance.BaseAddress + Mailbox0;
            var receiveMailbox = mailbox + 2 * MailboxStride;
            var pinFunction = (uint)instance.RxMuxFunction << 8;
            const uint halt = 1u << 28, disableSelfReception = 1u << 17, transmitting = 1u << 6, receiveFlag = 1u << 2;
            const uint receiveId = 0x321, receiveEmpty = 4u << 24;
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            can.SetHostAck(true);
            bus.WriteDoubleWord(instance.RxMuxRegister, pinFunction);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, pinFunction);
            bus.WriteDoubleWord(instance.BaseAddress + 4, 0x01320004); // 500 kbit/s.
            bus.WriteDoubleWord(receiveMailbox + 4, receiveId << 18);
            bus.WriteDoubleWord(receiveMailbox, receiveEmpty);
            bus.WriteDoubleWord(mask, receiveFlag);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();
            can.OnFrameReceived(new CANMessageFrame(receiveId, new byte[] { 0x5a }));
            Equal(receiveFlag, bus.ReadDoubleWord(flags), "a frame sets IFLAG before the transmit reset");
            Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "the receive flag asserts the IRQ before reset");

            var transmitMailboxes = new (ulong Address, uint Control, uint Id, uint Data0, uint Data1)[]
            {
                (mailbox, 0x0c080012, 0x456, 0xa5443322, 0x88776655),
                (mailbox + MailboxStride, 0x0c080034, 0x123, 0x2153abc4, 0xcb8a6410),
            };
            for(var index = 0; index < transmitMailboxes.Length; ++index)
            {
                var (address, control, id, data0, data1) = transmitMailboxes[index];
                bus.WriteDoubleWord(address + 4, id << 18);
                bus.WriteDoubleWord(address + 8, data0);
                bus.WriteDoubleWord(address + 12, data1);
                bus.WriteDoubleWord(address, control);
                if(index == 0)
                {
                    RunFor(10_000);
                    Equal(transmitting, bus.ReadDoubleWord(esr) & transmitting, "the first mailbox is on the wire before the second is armed");
                }
            }

            CompleteSoftwareReset(bus, mcr, bus.ReadDoubleWord(mcr));
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "SOFTRST enters Freeze during transmission");
            Equal(0, bus.ReadDoubleWord(esr) & transmitting, "SOFTRST clears active transmit status");
            Equal(0, bus.ReadDoubleWord(mask) | bus.ReadDoubleWord(flags), "SOFTRST clears the mailbox flags and masks");
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "SOFTRST lowers the mailbox interrupt");
            RunFor(350_000);
            Equal(0, (uint)sent.Count, "the old transmit work cannot finish while frozen");
            Equal(0, bus.ReadDoubleWord(flags), "the old transmit work cannot publish completion flags");

            foreach(var (address, control, id, data0, data1) in transmitMailboxes)
            {
                Equal(control, bus.ReadDoubleWord(address), $"SOFTRST retains C/S for TX ID {id:x}");
                Equal(id << 18, bus.ReadDoubleWord(address + 4), $"SOFTRST retains identifier for TX ID {id:x}");
                Equal(data0, bus.ReadDoubleWord(address + 8), $"SOFTRST retains the first data word for TX ID {id:x}");
                Equal(data1, bus.ReadDoubleWord(address + 12), $"SOFTRST retains the second data word for TX ID {id:x}");
            }

            bus.WriteDoubleWord(mcr, (bus.ReadDoubleWord(mcr) | disableSelfReception) & ~halt);
            RunFor(700_000);
            Equal(2, (uint)sent.Count, "fresh arbitration transmits each retained mailbox once");
            Equal(transmitMailboxes[1].Id, sent[0].Id, "the previously queued identifier wins fresh arbitration");
            Equal(transmitMailboxes[0].Id, sent[1].Id, "the interrupted identifier transmits after the fresh winner");
            Equal(3, bus.ReadDoubleWord(flags), "only the freshly transmitted mailboxes assert completion flags");
            CheckSoftwareResetRearm(machine, can);
            Console.WriteLine("IPK FlexCAN software reset checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckSoftwareResetRearm(IMachine machine, YuntuFlexCAN owner)
        {
            const uint softReset = 1u << 25, interruptMask = 1;
            const ulong clock = 1_000_000, resetNanoseconds = 2_000;
            const long mcr = (long)ModuleConfiguration, imask = (long)InterruptMask1;

            foreach(var (rearm, gate, scenario) in new[]
            {
                (false, false, "cancelled"),
                (true, false, "rearmed"),
                (true, true, "rearmed with its clock gated"),
            })
            {
                // Register the fixture timer first so the old SOFTRST acknowledgement is already
                // due but has yet to run when the fixture cancels the request.
                var cancel = new LimitTimer(machine.ClockSource, clock, owner, "FlexCAN reset before queued acknowledgement",
                    limit: 2, workMode: WorkMode.OneShot, eventEnabled: true);
                var can = new SoftResetFixturePeripheral(machine, clock);
                can.Reset();
                cancel.LimitReached += () =>
                {
                    can.Reset();
                    can.WriteDoubleWord(imask, interruptMask);
                    if(rearm)
                    {
                        can.WriteDoubleWord(mcr, can.ReadDoubleWord(mcr) | softReset);
                    }
                    if(gate)
                    {
                        can.SetClockEnabled(false);
                    }
                };

                can.WriteDoubleWord(mcr, can.ReadDoubleWord(mcr) | softReset);
                cancel.Enabled = true;
                RunFor(resetNanoseconds);
                Equal(interruptMask, can.ReadDoubleWord(imask), $"the old acknowledgement leaves the {scenario} controller intact");

                if(!rearm)
                {
                    Equal(0, can.ReadDoubleWord(mcr) & softReset, "the cancelled reset never restarts");
                    continue;
                }
                if(gate)
                {
                    RunFor(resetNanoseconds);
                    Equal(interruptMask, can.ReadDoubleWord(imask), "the new reset preserves registers while gated");
                    can.SetClockEnabled(true);
                }
                RunFor(resetNanoseconds - 1);
                Equal(softReset, can.ReadDoubleWord(mcr) & softReset, $"the {scenario} reset still needs both clock phases");
                Equal(interruptMask, can.ReadDoubleWord(imask), $"the {scenario} reset has not changed registers early");
                RunFor(1);
                Equal(0, can.ReadDoubleWord(mcr) & softReset, $"the {scenario} reset clears at its own acknowledgement");
                Equal(0, can.ReadDoubleWord(imask), $"the {scenario} acknowledgement resets the registers once");
            }
        }

        private sealed class SoftResetFixturePeripheral : IPKFlexCAN
        {
            public SoftResetFixturePeripheral(IMachine machine, ulong frequency) : base(machine)
            {
                this.frequency = frequency;
            }

            public void SetClockEnabled(bool enabled)
            {
                clockEnabled = enabled;
                RefreshClock();
            }

            protected override bool BusClockEnabled => clockEnabled;

            protected override ulong ProtocolClockFrequency => clockEnabled ? frequency : 0;

            private readonly ulong frequency;
            private bool clockEnabled = true;
        }

        public static void CheckYuntuFlexCANFreezeExitBusSynchronization(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var port = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var esr = instance.BaseAddress + 0x20;
            const uint halt = 1u << 28, freezeAck = 1u << 24;
            const uint synchronized = 1u << 18, idle = 1u << 7, transmit = 1u << 6, receive = 1u << 3;
            const uint activityMask = synchronized | idle | transmit | receive;
            const ulong nominalBitNanoseconds = 2_000;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            port.OnGPIO(instance.RxPin, true);
            port.OnGPIO(instance.RxPin, false);

            var frozen = bus.ReadDoubleWord(mcr);
            Equal(freezeAck, frozen & freezeAck, "the controller starts in Freeze");
            bus.WriteDoubleWord(instance.BaseAddress + 4, 0x01320004); // FXOSC, 500 kbit/s nominal.
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            RunFor(22 * nominalBitNanoseconds);
            Equal(0, bus.ReadDoubleWord(mcr) & freezeAck, "the prescaler resumes while RX is dominant");
            Equal(0, bus.ReadDoubleWord(esr) & activityMask, "dominant RX prevents bus synchronization after Freeze");

            port.OnGPIO(instance.RxPin, true);
            RunFor(10 * nominalBitNanoseconds);
            Equal(0, bus.ReadDoubleWord(esr) & activityMask, "ten recessive bits are insufficient to synchronize");
            RunFor(2 * nominalBitNanoseconds);
            Equal(synchronized | idle, bus.ReadDoubleWord(esr) & activityMask, "a recessive sequence lets the controller synchronize");
            Console.WriteLine("IPK FlexCAN bus synchronization after Freeze checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANRecoveryEdgeFilter(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            var mailbox = address + Mailbox0;
            var pinMux = (uint)instance.RxMuxFunction << 8;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint halt = 1u << 28, freezeAcknowledge = 1u << 24, filterDisable = 1u << 11;
            const uint faultStateMask = 3u << 4, busOff = 2u << 4;
            const uint nominalTiming = 0x01320004, manualRecovery = 1u << 6, recoveryWindowComplete = 1u << 19;
            const ulong sequence = 22_000, twoQuanta = 250;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, pinMux);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, pinMux);

            StartRecovery(filterEnabled: true);
            port.OnGPIO(instance.RxPin, false);
            var beforeDominant = ReadProgress();
            RunFor(twoQuanta - 1);
            Equal(beforeDominant, ReadProgress(), "a pulse still being qualified cannot add a recovery sequence");
            RunFor(1);
            RunFor(3 * sequence);
            Equal(beforeDominant, ReadProgress(), "a qualified dominant RX pulse stops recovery progress");
            port.OnGPIO(instance.RxPin, true);
            RunFor(sequence - 1);
            Equal(beforeDominant, ReadProgress(), "recovery restarts the incomplete sequence on the recessive edge");
            RunFor(1);
            Equal(beforeDominant + 1, ReadProgress(), "eleven fresh recessive bits count after a qualified pulse");

            RunFor(sequence - 100);
            port.OnGPIO(instance.RxPin, false);
            RunFor(200);
            port.OnGPIO(instance.RxPin, true);
            Equal(beforeDominant + 2, ReadProgress(), "the filter rejects a pulse shorter than two nominal quanta");

            StartRecovery(filterEnabled: false);
            port.OnGPIO(instance.RxPin, false);
            var beforeUnfilteredPulse = ReadProgress();
            RunFor(200);
            port.OnGPIO(instance.RxPin, true);
            RunFor(sequence - 1);
            Equal(beforeUnfilteredPulse, ReadProgress(), "EDFLTDIS makes the same short pulse restart the sequence");
            RunFor(1);
            Equal(beforeUnfilteredPulse + 1, ReadProgress(), "the unfiltered input also requires eleven fresh recessive bits");

            StartRecovery(filterEnabled: true);
            port.OnGPIO(instance.RxPin, false);
            RunFor(twoQuanta);
            var remaining = 128 - ReadProgress();
            port.OnGPIO(instance.RxPin, true);
            RunFor(remaining * sequence - 100);
            Equal(busOff, bus.ReadDoubleWord(esr) & faultStateMask, "recovery awaits the last sequence");
            port.OnGPIO(instance.RxPin, false);
            RunFor(200);
            port.OnGPIO(instance.RxPin, true);
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(esr) & faultStateMask, "a rejected pulse across the deadline cannot strand the controller in Bus Off");

            // The replay starts after one 2 µs arbitration slot. This frame has 54 bits through EOF and 3 bits of intermission.
            StartRecovery(filterEnabled: true);
            can.QueueReplayFrame("123#A5");
            RunFor(100_000);
            var beforeReplayTail = ReadProgress();
            port.OnGPIO(instance.RxPin, false);
            RunFor(2_000);
            port.OnGPIO(instance.RxPin, true);
            RunFor(14_000);
            Equal(beforeReplayTail, ReadProgress(), "a qualified pulse invalidates a sequence spanning the replay tail");
            RunFor(7_999);
            Equal(beforeReplayTail, ReadProgress(), "the new sequence still needs one nanosecond");
            RunFor(1);
            Equal(beforeReplayTail + 1, ReadProgress(), "the next sequence spans the remaining replay tail and idle bus");

            StartRecovery(filterEnabled: true);
            can.QueueReplayFrame("123#A5");
            RunFor(115_900);
            beforeReplayTail = ReadProgress();
            port.OnGPIO(instance.RxPin, false);
            RunFor(100);
            Equal(beforeReplayTail, ReadProgress(), "the replay tail waits for a pending RX pulse");
            RunFor(100);
            port.OnGPIO(instance.RxPin, true);
            Equal(beforeReplayTail + 1, ReadProgress(), "a rejected pulse preserves the recessive sequence across intermission");

            StartRecovery(filterEnabled: true);
            can.QueueReplayFrame("123#A5");
            RunFor(100_000);
            beforeReplayTail = ReadProgress();
            bus.WriteDoubleWord(clock, 0);
            RunFor(2_000);
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(21_999);
            Equal(beforeReplayTail, ReadProgress(), "replay tail time before the clock restarted cannot finish a sequence");
            RunFor(1);
            Equal(beforeReplayTail + 1, ReadProgress(), "counting resumes from the clock restart in the replay tail");

            StartRecovery(filterEnabled: true, holdRecovery: true);
            port.OnGPIO(instance.RxPin, false);
            RunFor(twoQuanta);
            port.OnGPIO(instance.RxPin, true);
            RunFor(sequence + 1_000);
            var beforeFreeze = ReadProgress();
            var normalMcr = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mcr, normalMcr | halt);
            Equal(freezeAcknowledge, bus.ReadDoubleWord(mcr) & freezeAcknowledge, "CAN0 acknowledges Freeze during Bus Off");
            Equal(ClockEnable, bus.ReadDoubleWord(clock) & ClockEnable, "The IPC clock stays enabled in Freeze");
            RunFor(3_000_000);
            Equal(beforeFreeze, ReadProgress(), "Freeze suspends Bus Off recovery with the IPC clock enabled");
            Equal(busOff, bus.ReadDoubleWord(esr) & (faultStateMask | recoveryWindowComplete), "Freeze cannot complete Bus Off recovery");

            bus.WriteDoubleWord(mcr, normalMcr);
            Equal(0, bus.ReadDoubleWord(mcr) & freezeAcknowledge, "CAN0 leaves Freeze during Bus Off");
            RunFor(sequence - 1);
            Equal(beforeFreeze, ReadProgress(), "The incomplete sequence from before Freeze is discarded");
            RunFor(1);
            Equal(beforeFreeze + 1, ReadProgress(), "Eleven fresh recessive bits count after Freeze exits");
            RunFor(3_000_000);
            Equal(128, ReadProgress(), "manual recovery counts all 128 sequences");
            Equal(busOff | recoveryWindowComplete, bus.ReadDoubleWord(esr) & (faultStateMask | recoveryWindowComplete),
                "BOFFDONEINT is visible while manual recovery holds Bus Off");
            can.QueueReplayFrame("123#A5");
            RunFor(104_000);
            bus.WriteDoubleWord(address + 4, nominalTiming);
            RunFor(sequence - 1);
            Equal(busOff, bus.ReadDoubleWord(esr) & faultStateMask, "manual rejoin needs a full sequence after BOFFREC clears");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(esr) & faultStateMask, "the manual rejoin sequence spans intermission and idle bus");

            StartRecovery(filterEnabled: true, holdRecovery: true);
            normalMcr = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mcr, normalMcr | halt);
            Equal(freezeAcknowledge, bus.ReadDoubleWord(mcr) & freezeAcknowledge, "Freeze permits reconfiguring the nominal bit period");
            var beforeTimingChange = ReadProgress();
            const uint slowerTiming = 0x03320004; // 250 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 4, slowerTiming | manualRecovery);
            Equal(slowerTiming | manualRecovery, bus.ReadDoubleWord(address + 4), "Freeze accepts the new prescaler");
            bus.WriteDoubleWord(mcr, normalMcr);
            RunFor(2 * sequence - 1);
            Equal(beforeTimingChange, ReadProgress(), "Bus Off recovery waits for eleven bits at the newly programmed rate");
            RunFor(1);
            Equal(beforeTimingChange + 1, ReadProgress(), "a new-rate sequence completes after 44 microseconds");

            const ulong systemClock = 0x4007c000, clockDividers = systemClock + 4, pllControl = systemClock + 0x20;
            const uint fractionalTiming = 0x04222003; // FAST_BUS, 5 × 13 quanta per bit.
            bus.WriteDoubleWord(clockDividers, 0x101); // Core /1, fast bus /2, slow bus /2.
            bus.WriteDoubleWord(pllControl, 0x00180a11); // FIRC / 11 × 25 / 2 = 1200000000/11 Hz.
            bus.WriteDoubleWord(systemClock, 1);
            RunFor(600_000);
            StartRecovery(filterEnabled: false, holdRecovery: true, timing: fractionalTiming, holdDominant: true);
            Equal(0, ReadProgress(), "a dominant RX holds recovery before its first recessive group");
            port.OnGPIO(instance.RxPin, true);
            RunFor(26_216);
            Equal(1, ReadProgress(), "the second group is not complete at 26216 ns");
            RunFor(1);
            Equal(2, ReadProgress(), "the second group completes at the cumulative deadline of 26217 ns");
            RunFor(39_324 - 26_217);
            Equal(2, ReadProgress(), "the third group is not complete one nanosecond early");
            RunFor(1);
            Equal(3, ReadProgress(), "the exact PLL ratio puts the third group at 39325 ns");
            RunFor(1_677_866 - 39_325);
            Equal(127, ReadProgress(), "one nanosecond before the 128th group");
            Equal(busOff, bus.ReadDoubleWord(esr) & (faultStateMask | recoveryWindowComplete), "BOFFDONEINT waits until the last group");
            RunFor(1);
            Equal(128, ReadProgress(), "the 128th group completes at 1677867 ns");
            Equal(busOff | recoveryWindowComplete, bus.ReadDoubleWord(esr) & (faultStateMask | recoveryWindowComplete),
                "BOFFDONEINT is visible at the cumulative deadline while manual recovery holds Bus Off");

            StartRecovery(filterEnabled: false, holdRecovery: true, timing: fractionalTiming, holdDominant: true);
            port.OnGPIO(instance.RxPin, true);
            RunFor(14_109);
            Equal(1, ReadProgress(), "the original rate has completed one group and started another");
            bus.WriteDoubleWord(clockDividers, 0x200); // Core /1, fast bus /3, slow bus /1.
            Equal(1, ReadProgress(), "changing the bus divider keeps the complete old-rate group");
            RunFor(19_662);
            Equal(1, ReadProgress(), "the new rate needs eleven fresh recessive bits");
            RunFor(1);
            Equal(2, ReadProgress(), "the first new-rate group completes at 19663 ns");

            Console.WriteLine("IPK FlexCAN recovery edge filter checks passed");
            Environment.ExitCode = 0;

            void StartRecovery(bool filterEnabled, bool holdRecovery = false, uint timing = nominalTiming, bool holdDominant = false)
            {
                can.Reset();
                port.OnGPIO(instance.RxPin, true);
                const uint peripheralClock = 1u << 13, moduleDisable = 1u << 31;
                if((timing & peripheralClock) != 0)
                {
                    var frozen = bus.ReadDoubleWord(mcr);
                    bus.WriteDoubleWord(mcr, frozen | moduleDisable);
                    bus.WriteDoubleWord(address + 4, peripheralClock);
                    bus.WriteDoubleWord(mcr, frozen);
                }
                bus.WriteDoubleWord(address + 4, timing | (holdRecovery ? manualRecovery : 0));
                var control2 = address + 0x34;
                if(!filterEnabled)
                {
                    bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | filterDisable);
                }
                bus.WriteDoubleWord(ecr, 248);
                bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) & ~halt);
                WaitForBusIntegration();
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                can.SetTransmitBitError(true);
                bus.WriteDoubleWord(mailbox, 0x0c010000);
                if(holdDominant)
                {
                    // Interrupt the bus before the error delimiter and intermission finish.
                    for(var elapsed = 0; elapsed < 200_000 && (bus.ReadDoubleWord(esr) & faultStateMask) != busOff; elapsed += 1_000)
                    {
                        RunFor(1_000);
                    }
                    port.OnGPIO(instance.RxPin, false);
                }
                RunFor(200_000);
                can.SetTransmitBitError(false);
                Equal(busOff, bus.ReadDoubleWord(esr) & faultStateMask, "the seeded transmit error enters Bus Off");
            }

            uint ReadProgress() => bus.ReadDoubleWord(ecr) & 0xff;
        }

        public static void CheckYuntuFlexCANConfigurationProtection(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var control1 = instance.BaseAddress + 4;
            var control2 = instance.BaseAddress + 0x34;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint supervisor = 1u << 23, wakeSource = 1u << 19;
            const uint freeze = 1u << 30, halt = 1u << 28, freezeAck = 1u << 24, fdEnable = 1u << 11;
            const uint tripleSampling = 1u << 7, nominalSegment1 = 2u << 19;
            const uint edgeFilterDisable = 1u << 11, protocolExceptionEnable = 1u << 14;
            const uint softReset = 1u << 25;
            const uint protectedControl2 = edgeFilterDisable | protocolExceptionEnable;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            var control2Reset = bus.ReadDoubleWord(control2);
            Equal(supervisor, bus.ReadDoubleWord(mcr) & supervisor, "SUPV resets to supervisor mode");
            bus.WriteDoubleWord(mcr, freeze | supervisor | 0xf);
            Equal(0, bus.ReadDoubleWord(mcr) & freezeAck, "the controller has left Freeze");
            bus.WriteDoubleWord(mcr, freeze | wakeSource | 0xf);
            bus.WriteDoubleWord(control1, tripleSampling);
            bus.WriteDoubleWord(control2, protectedControl2);
            Equal(supervisor, bus.ReadDoubleWord(mcr) & (supervisor | wakeSource), "Normal protects SUPV and WAKSRC");
            Equal(0, bus.ReadDoubleWord(control1) & tripleSampling, "Normal protects SMP");
            Equal(0, bus.ReadDoubleWord(control2) & protectedControl2, "Normal protects EDFLTDIS and PREXCEN");

            bus.WriteDoubleWord(mcr, freeze | halt | wakeSource | 0xf);
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "the controller has entered Freeze");
            Equal(supervisor, bus.ReadDoubleWord(mcr) & (supervisor | wakeSource), "requesting Freeze does not unlock fields in the same write");
            bus.WriteDoubleWord(mcr, freeze | halt | wakeSource | 0xf);
            bus.WriteDoubleWord(control1, nominalSegment1 | tripleSampling);
            bus.WriteDoubleWord(control2, protectedControl2);
            Equal(wakeSource, bus.ReadDoubleWord(mcr) & (supervisor | wakeSource), "Freeze allows SUPV and WAKSRC writes");
            Equal(tripleSampling, bus.ReadDoubleWord(control1) & tripleSampling, "Freeze allows triple sampling for classic CAN");
            Equal(protectedControl2, bus.ReadDoubleWord(control2) & protectedControl2, "Freeze allows EDFLTDIS and PREXCEN writes");

            bus.WriteDoubleWord(control1, nominalSegment1);
            bus.WriteDoubleWord(mcr, freeze | halt | fdEnable | 0xf);
            bus.WriteDoubleWord(control1, nominalSegment1 | tripleSampling);
            Equal(0, bus.ReadDoubleWord(control1) & tripleSampling, "CAN FD blocks an attempt to enable triple sampling");

            var control2BeforeReset = bus.ReadDoubleWord(control2);
            bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) | softReset);
            RunFor(1_000);
            Equal(supervisor, bus.ReadDoubleWord(mcr) & (supervisor | wakeSource), "soft reset restores the MCR settings");
            Equal(control2BeforeReset, bus.ReadDoubleWord(control2), "soft reset retains the CTRL2 settings");
            bus.WriteDoubleWord(clock, ClockEnable | 2u);
            Equal(control2Reset, bus.ReadDoubleWord(control2), "IPC reset restores the CTRL2 settings");
            Console.WriteLine("IPK FlexCAN configuration protection checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANHighResolutionTimestamps(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mcr = address + ModuleConfiguration;
            var control2 = address + 0x34;
            var tx = address + Mailbox0;
            var rx = tx + MailboxStride;
            var flags = address + InterruptFlag1;
            var hrTx = address + 0xc30;
            var hrRx = hrTx + 4;
            var hrSerial = address + 0xc20;
            const uint halt = 1u << 28, writeMemoryInFreeze = 1u << 28, disableSelfReception = 1u << 17;
            const uint captureMask = 3u << 6, end = 1u << 6, start = 2u << 6, reserved = 3u << 6;
            const uint low = 1u << 8, high = 2u << 8, iso = 1u << 12, fdEnable = 1u << 11, loopback = 1u << 12;
            const uint rxEmpty = 4u << 24, payload = 0xa5000000, txCode = 0x0c010000, id = 0x123;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(mcr);
            var control = bus.ReadDoubleWord(control2);

            void Configure(uint capture, uint mailboxBase, uint moduleOptions = disableSelfReception, bool enableLoopback = false)
            {
                var requested = frozen | moduleOptions;
                bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) | halt);
                bus.WriteDoubleWord(mcr, requested);
                bus.WriteDoubleWord(control2, control | capture | mailboxBase | iso | writeMemoryInFreeze);
                bus.WriteDoubleWord(address + 4, 0x01320004u | (enableLoopback ? loopback : 0));
                bus.WriteDoubleWord(address + 0x10, 0x1fffffff);
                bus.WriteDoubleWord(address + 0xc04, 0x00000c21);
                bus.WriteDoubleWord(rx + 4, id << 18);
                bus.WriteDoubleWord(rx, rxEmpty);
                bus.WriteDoubleWord(flags, 3);
                bus.WriteDoubleWord(mcr, requested & ~halt);
                if(!enableLoopback)
                {
                    WaitForBusIntegration();
                }
            }

            void ArmTransmit()
            {
                bus.WriteDoubleWord(tx + 4, id << 18);
                bus.WriteDoubleWord(tx + 8, payload);
                bus.WriteDoubleWord(tx, txCode);
            }

            bus.WriteDoubleWord(hrSerial, 0xfeedbeef);
            Equal(0, bus.ReadDoubleWord(hrSerial), "RX SMB timestamp RAM is protected outside initialization access");
            bus.WriteDoubleWord(control2, control | writeMemoryInFreeze);
            bus.WriteDoubleWord(hrSerial, 0xfeedbeef);
            bus.WriteDoubleWord(hrSerial + 4, 0xaabbccdd);
            Equal(0xfeedbeef, bus.ReadDoubleWord(hrSerial), "SDK can initialize the first RX SMB timestamp");
            Equal(0xaabbccdd, bus.ReadDoubleWord(hrSerial + 4), "SDK can initialize the second RX SMB timestamp");

            Configure(start, low);
            bus.WriteDoubleWord(control2, control | end);
            Equal(start, bus.ReadDoubleWord(control2) & captureMask, "Normal mode rejects changing TSTAMPCAP");
            can.ConfigureHighResolutionTimer(1_000_000, 0x12340000);
            ArmTransmit();
            RunFor(145_000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "the transmitted frame is acknowledged");
            Equal(0x12340002, bus.ReadDoubleWord(hrTx), "TX captures the 32-bit timer at SOF after the arbitration slot");
            Equal(2, bus.ReadDoubleWord(tx) & 0xffff, "MBTSBASE selects the lower half for the TX mailbox");

            Configure(end, high);
            can.ConfigureHighResolutionTimer(1_000_000, 0xabcd0000);
            can.QueueReplayFrame("123#A5");
            RunFor(145_000);
            Equal(2, bus.ReadDoubleWord(flags) & 2, "the replay frame was received");
            Equal(0xabcd006c, bus.ReadDoubleWord(hrRx), "RX validity capture at the sixth EOF bit precedes end of transmission by one bit");
            Equal(0xabcd, bus.ReadDoubleWord(rx) & 0xffff, "MBTSBASE selects the upper half for the RX mailbox");
            Equal(0xabcd006c, bus.ReadDoubleWord(hrSerial), "the same capture first occupies the RX SMB");
            Equal(0xaabbccdd, bus.ReadDoubleWord(hrSerial + 4), "the unused RX SMB retains its value");

            Configure(reserved, low, disableSelfReception | fdEnable);
            can.ConfigureHighResolutionTimer(1_000_000, 0xfffffff0);
            can.QueueReplayFrame("123##5A5");
            RunFor(145_000);
            Equal(2, bus.ReadDoubleWord(flags) & 2, "the BRS frame passed filtering");
            Equal(16, bus.ReadDoubleWord(hrRx), "FD captures the reserved bit at 32 us and wraps the 32-bit timer");
            Equal(16, bus.ReadDoubleWord(rx) & 0xffff, "FD mailbox uses the captured value");

            Configure(end, low, moduleOptions: 0, enableLoopback: true);
            can.ConfigureHighResolutionTimer(1_000_000, 0x12340000);
            ArmTransmit();
            RunFor(145_000);
            Equal(3, bus.ReadDoubleWord(flags) & 3, "loopback sets both completion flags");
            Equal(2, bus.ReadDoubleWord(hrTx) - bus.ReadDoubleWord(hrRx), "loopback receives one nominal bit before TX validity");

            Configure(reserved, low, moduleOptions: fdEnable, enableLoopback: true);
            bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) | halt);
            bus.WriteDoubleWord(address + 0xc00, 1u << 31); // Permit BRS.
            bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) & ~halt);
            can.ConfigureHighResolutionTimer(1_000_000, 0x20000);
            bus.WriteDoubleWord(tx + 4, id << 18);
            bus.WriteDoubleWord(tx + 8, payload);
            bus.WriteDoubleWord(tx, txCode | 0xc0000000);
            RunFor(10_000);
            bus.WriteDoubleWord(clock, 0);
            RunFor(50_000);
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(145_000);
            Equal(3, bus.ReadDoubleWord(flags) & 3, "FD loopback resumes after the protocol clock gate");
            Equal(0x20050, bus.ReadDoubleWord(hrTx), "the reserved-bit capture follows the delayed protocol event");
            Equal(0x20050, bus.ReadDoubleWord(hrRx), "FD loopback shares the capture at the reserved bit");

            Configure(start, low);
            can.ConfigureHighResolutionTimer(0);
            can.QueueReplayFrame("123#A5");
            RunFor(145_000);
            Equal(2, bus.ReadDoubleWord(flags) & 2, "legacy timing still receives frames without a configured high-resolution source");
            Equal(0x20050, bus.ReadDoubleWord(hrRx), "without a source the high-resolution RAM retains the previous capture");

            CheckEnhancedFifoTimestamps(can, bus, address);
            Console.WriteLine("IPK FlexCAN high-resolution timestamp checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANTimestampECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var control2 = address + 0x34;
            var mailbox = address + Mailbox0 + MailboxStride;
            var flags = address + InterruptFlag1;
            var serialTimestamp = address + 0xc20;
            var mailboxTimestamp = address + 0xc34;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var report = address + 0xaf0;
            var raw = address + 0xaf4;
            var status = address + 0xafc;
            const uint halt = 1u << 28, freezeAck = 1u << 24, writeRAM = 1u << 28, writeECC = 1u << 29;
            const uint captureSOF = 2u << 6, mailboxLow = 1u << 8, fdEnable = 1u << 11;
            const uint hostInjection = 1u << 15, internalInjection = 1u << 14, freezeOnError = 1u << 7;
            const uint correctable = 1u << 16, internalError = 1u << 18, hostError = 1u << 19, uncorrectable = 1u << 24;
            const uint host = 4u << 16, moveIn = 1u << 16, serialRAM = 0x608, mailboxRAM = 0x614;
            const uint rxEmpty = 4u << 24, rxFlag = 1u << 1, identifier = 0x123, captured = 0x11223344;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(address);
            var control = bus.ReadDoubleWord(control2) | writeECC | captureSOF | mailboxLow;
            bus.WriteDoubleWord(control2, control | writeRAM);
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(serialTimestamp, captured);
            bus.WriteDoubleWord(mailboxTimestamp, captured);
            bus.WriteDoubleWord(injectionAddress, serialRAM);
            bus.WriteDoubleWord(dataPattern, 1);
            bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
            Equal(captured & 0xff, bus.ReadByte(serialTimestamp), "serial timestamp byte reads correct data");
            Equal(host | serialRAM, bus.ReadDoubleWord(report), "the capture is reported at the serial timestamp RAM address");
            Equal(captured ^ 1, bus.ReadDoubleWord(raw), "the serial timestamp report includes the injected bit");
            bus.WriteDoubleWord(status, correctable);

            bus.WriteDoubleWord(injectionAddress, mailboxRAM);
            bus.WriteDoubleWord(dataPattern, 3);
            bus.WriteDoubleWord(memoryControl, hostInjection | hostError);
            ExpectMailboxBusFault(() => bus.ReadDoubleWord(mailboxTimestamp));
            Equal(uncorrectable | host | mailboxRAM, bus.ReadDoubleWord(report), "mailbox timestamp RAM has its own ECC address");
            Equal(hostError, bus.ReadDoubleWord(status), "reading the faulted timestamp sets the host flag");
            bus.WriteDoubleWord(status, hostError);
            bus.WriteDoubleWord(control2, control);
            bus.WriteDoubleWord(address, frozen & ~halt);

            ReceiveLocked(captured, 0xa5);
            bus.WriteDoubleWord(injectionAddress, serialRAM);
            bus.WriteDoubleWord(dataPattern, 1);
            bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
            bus.ReadDoubleWord(address + 8);
            Equal(moveIn | serialRAM, bus.ReadDoubleWord(report), "unlock checks the held timestamp as a move-in read");
            Equal(correctable, bus.ReadDoubleWord(status), "the captured time passes through ECC");
            Equal(captured, bus.ReadDoubleWord(mailboxTimestamp), "the corrected timestamp is published with the frame");
            Equal(rxFlag, bus.ReadDoubleWord(flags) & rxFlag, "a corrected timestamp allows the receive flag");

            ReceiveLocked(0xaabbccdd, 0x5a);
            bus.WriteDoubleWord(dataPattern, 3);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalError | freezeOnError);
            bus.ReadDoubleWord(address + 8);
            Equal(uncorrectable | moveIn | serialRAM, bus.ReadDoubleWord(report), "a late timestamp fault is reported as move-in");
            Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "an uncorrectable timestamp read requests Freeze");
            Equal(0, bus.ReadDoubleWord(flags) & rxFlag, "a failed timestamp read does not complete the mailbox");
            Equal(captured, bus.ReadDoubleWord(mailboxTimestamp), "a fault leaves the previous capture intact");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "a fault leaves the previous payload intact");

            ReceiveLocked(captured, 0x5a);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
            bus.ReadDoubleWord(address + 8);
            Equal(rxFlag, bus.ReadDoubleWord(flags) & rxFlag, "without Freeze the mailbox receives despite the bad timestamp");
            Equal(captured ^ 3, bus.ReadDoubleWord(mailboxTimestamp), "the full capture contains the corruption from the move-in read");
            Equal(captured & 0xffff, bus.ReadDoubleWord(mailbox) & 0xffff, "the 16-bit mailbox timestamp was latched before the move-in fault");

            can.Reset();
            frozen = bus.ReadDoubleWord(address) | fdEnable;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(control2, control);
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(address + 0xc0c, 1u << 31);
            bus.WriteDoubleWord(address + 0x3000, (identifier << 16) | 0x7ff);
            bus.WriteDoubleWord(address + 0x3004, uint.MaxValue); // Disable the unused second filter.
            bus.WriteDoubleWord(address, frozen & ~halt);
            bus.WriteDoubleWord(injectionAddress, serialRAM);
            bus.WriteDoubleWord(dataPattern, 3);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
            can.ConfigureHighResolutionTimer(1_000_000, captured);
            can.OnFrameReceived(new CANMessageFrame(identifier, new byte[] { 0xa5 }, fdFormat: true));
            Equal(uncorrectable | moveIn | serialRAM, bus.ReadDoubleWord(report), "the enhanced FIFO reads the serial timestamp through ECC");
            Equal(captured ^ 3, bus.ReadDoubleWord(address + 0x2010), "the enhanced FIFO stores the moved timestamp beside IDHIT");

            const uint fifoAvailable = 1u << 28, heldId = 0x321, heldCapture = 0xaabbccdd;
            bus.WriteDoubleWord(address + 0xc14, fifoAvailable);
            bus.WriteDoubleWord(status, internalError);
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(mailbox + 4, heldId << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.ReadDoubleWord(mailbox);
            can.ConfigureHighResolutionTimer(1_000_000, heldCapture);
            can.OnFrameReceived(new CANMessageFrame(heldId, new byte[] { 0x5a }, fdFormat: true));
            Equal(0, bus.ReadDoubleWord(flags) & rxFlag, "the first SMB retains its timestamp while the mailbox is locked");

            bus.WriteDoubleWord(injectionAddress, serialRAM + 4);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
            can.ConfigureHighResolutionTimer(1_000_000, captured);
            can.OnFrameReceived(new CANMessageFrame(identifier, new byte[] { 0xa5 }, fdFormat: true));
            Equal(uncorrectable | moveIn | (serialRAM + 4), bus.ReadDoubleWord(report), "the FIFO reports the second SMB's timestamp address");
            Equal(captured ^ 3, bus.ReadDoubleWord(address + 0x2010), "the second capture is transferred independently");
            bus.ReadDoubleWord(address + 8);
            Equal(rxFlag, bus.ReadDoubleWord(flags) & rxFlag, "unlock still publishes the first capture");
            Equal(heldCapture, bus.ReadDoubleWord(mailboxTimestamp), "the second capture's error leaves the first capture intact");

            bus.WriteDoubleWord(address + 0xc14, fifoAvailable);
            bus.WriteDoubleWord(status, internalError);
            bus.WriteDoubleWord(injectionAddress, serialRAM);
            can.ConfigureHighResolutionTimer(0);
            can.OnFrameReceived(new CANMessageFrame(identifier, new byte[] { 0xa5 }, fdFormat: true));
            Equal(0, bus.ReadDoubleWord(status), "without a capture the receiver does not read stale timestamp RAM");
            Equal(0, bus.ReadDoubleWord(address + 0x2010), "without a capture the enhanced FIFO publishes a zero timestamp");
            Console.WriteLine("IPK FlexCAN timestamp ECC checks passed");
            Environment.ExitCode = 0;

            void ReceiveLocked(uint timestamp, byte payload)
            {
                bus.WriteDoubleWord(memoryControl, 0);
                bus.WriteDoubleWord(status, correctable | internalError);
                bus.WriteDoubleWord(address, frozen & ~halt);
                bus.WriteDoubleWord(flags, rxFlag);
                bus.WriteDoubleWord(mailbox + 4, identifier << 18);
                bus.WriteDoubleWord(mailbox, rxEmpty);
                bus.ReadDoubleWord(mailbox);
                can.ConfigureHighResolutionTimer(1_000_000, timestamp);
                can.OnFrameReceived(new CANMessageFrame(identifier, new[] { payload }));
                Equal(0, bus.ReadDoubleWord(flags) & rxFlag, "a locked mailbox defers copying the timestamp");
            }
        }

        private static void CheckEnhancedFifoTimestamps(YuntuFlexCAN can, IBusController bus, ulong address)
        {
            var mcr = address + ModuleConfiguration;
            var control2 = address + 0x34;
            var status = address + 0xc14;
            var output = address + 0x2000;
            const uint halt = 1u << 28, fdEnable = 1u << 11, captureMask = 3u << 6;
            const uint captureEnd = 1u << 6, mailboxTimestampMask = 3u << 8, mailboxTimestampHigh = 2u << 8;
            const uint fifoEnable = 1u << 31, fifoClear = 1u << 27, dataAvailable = 1u << 28, id = 0x123;
            const uint timerBase = 0xabcd0000;

            can.Reset();
            var frozen = bus.ReadDoubleWord(mcr) | fdEnable;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004);
            bus.WriteDoubleWord(control2, (bus.ReadDoubleWord(control2) & ~(captureMask | mailboxTimestampMask))
                | captureEnd | mailboxTimestampHigh);
            bus.WriteDoubleWord(address + 0xc0c, fifoEnable);
            bus.WriteDoubleWord(address + 0x3000, uint.MaxValue); // Disable the first standard filter.
            bus.WriteDoubleWord(address + 0x3004, (id << 16) | 0xfff);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            can.ConfigureHighResolutionTimer(1_000_000, timerBase);
            can.QueueReplayFrame("123#A5");
            RunFor(145_000);
            Equal(1, bus.ReadDoubleWord(status) & 63, "a replayed frame reaches the enhanced FIFO");
            var legacyTimestamp = bus.ReadDoubleWord(output) & 0xffff;
            if(legacyTimestamp == (timerBase >> 16))
            {
                throw new RecoverableException("MBTSBASE must not replace the enhanced FIFO's legacy timestamp");
            }
            Equal(1, bus.ReadDoubleWord(output + 12), "the filter hit follows the one-byte payload");
            Equal(timerBase + 108, bus.ReadDoubleWord(output + 16), "the FIFO stores the replay frame's end-of-frame capture");

            can.ConfigureHighResolutionTimer(1_000_000, 0x12345678);
            can.OnFrameReceived(new CANMessageFrame(id, new byte[64], fdFormat: true));
            Equal(timerBase + 108, bus.ReadDoubleWord(output + 16), "the queued capture is independent of subsequent timer changes");
            bus.WriteDoubleWord(status, dataAvailable);
            Equal(1, bus.ReadDoubleWord(output + 0x48), "the 64-byte frame's filter hit remains readable");
            Equal(0x12345678, bus.ReadDoubleWord(output + 0x4c), "the 64-byte frame's timestamp occupies the last output word");
            bus.WriteDoubleWord(status, dataAvailable);

            foreach(var (length, captureOffset) in new (int, ulong)[]
                { (0, 0xc), (5, 0x14), (12, 0x18), (20, 0x20), (24, 0x24), (32, 0x2c), (48, 0x3c) })
            {
                can.OnFrameReceived(new CANMessageFrame(id, new byte[length], fdFormat: length > 8));
                Equal(1, bus.ReadDoubleWord(output + captureOffset - 4), $"the {length}-byte frame's filter hit precedes its timestamp");
                Equal(0x12345678, bus.ReadDoubleWord(output + captureOffset), $"the {length}-byte frame's timestamp follows the documented layout");
                bus.WriteDoubleWord(status, dataAvailable);
            }

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(status, fifoClear); // Reuse the first slot, which previously held a capture.
            bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) & ~captureMask);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            can.OnFrameReceived(new CANMessageFrame(id, new byte[] { 0xa5 }));
            Equal(1, bus.ReadDoubleWord(output + 12), "disabling capture preserves the filter hit");
            Equal(0, bus.ReadDoubleWord(output + 16), "a reused slot has no timestamp when capture is disabled");
        }

        public static void CheckYuntuFlexCANSerialMessageBuffers(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            const ulong classicTx = 0xab0, classicRx0 = 0xac0, classicRx1 = 0xad0, fdTx = 0xf28, fdRx0 = 0xf70;
            const uint halt = 1u << 28, writeMemoryInFreeze = 1u << 28, fdEnable = 1u << 11, empty = 4u << 24;
            const uint txID = 0x189, firstRxID = 0x321, secondRxID = 0x455, sentinel = 0xbadc0ffe;
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004);
            bus.WriteDoubleWord(address + 0x10, 0x1fffffff);
            var frozen = bus.ReadDoubleWord(mcr);
            var control = bus.ReadDoubleWord(ctrl2);
            bus.WriteDoubleWord(address + classicTx, sentinel);
            bus.WriteDoubleWord(ctrl2, control | writeMemoryInFreeze);
            Equal(0, bus.ReadDoubleWord(address + classicTx), "Classic SMB rejects initialization with WRMFRZ clear");
            var windows = new (ulong Start, int Words)[] { (classicTx, 12), (fdTx, 54) };
            foreach(var (start, words) in windows)
            {
                for(var i = 0; i < words; i++)
                {
                    var word = address + start + (uint)(i * sizeof(uint));
                    bus.WriteDoubleWord(word, sentinel);
                    Equal(sentinel, bus.ReadDoubleWord(word), "the SDK can initialize every SMB word in Freeze");
                    bus.WriteDoubleWord(word, 0);
                }
            }

            var firstRx = mailbox + MailboxStride;
            var secondRx = firstRx + MailboxStride;
            bus.WriteDoubleWord(firstRx + 4, firstRxID << 18);
            bus.WriteDoubleWord(firstRx, empty);
            bus.WriteDoubleWord(secondRx + 4, secondRxID << 18);
            bus.WriteDoubleWord(secondRx, empty);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(mailbox + 4, txID << 18);
            bus.WriteDoubleWord(mailbox + 8, 0xffee0000);
            bus.WriteDoubleWord(mailbox, 0x0c020000);
            bus.WriteDoubleWord(mailbox + 8, 0x972d0000);
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(200_000);
            Equal(1, (uint)sent.Count, "the classic frame reaches the bus");
            Equal(0x97, sent[0].Data[0], "move-out copies the mailbox contents at the start of transmission");
            Equal(0, bus.ReadDoubleWord(address + classicTx + 4), "the raw SMB is hidden in Normal mode");
            bus.WriteDoubleWord(address + classicTx + 4, sentinel);

            bus.ReadDoubleWord(firstRx);
            can.OnFrameReceived(new CANMessageFrame(firstRxID, new byte[] { 0x21, 0x76 }));
            can.OnFrameReceived(new CANMessageFrame(secondRxID, new byte[] { 0x44, 0x55 }));
            Equal(4, bus.ReadDoubleWord(flags) & 6, "the second receive SMB transfers while the first mailbox is locked");
            bus.WriteDoubleWord(mcr, frozen);
            Equal(txID << 18, bus.ReadDoubleWord(address + classicTx + 4), "classic TX SMB retains the arbitration winner's ID");
            Equal(0x972d0000, bus.ReadDoubleWord(address + classicTx + 8), "classic TX SMB retains transmitted bytes in mailbox order");
            Equal(firstRxID << 18, bus.ReadDoubleWord(address + classicRx0 + 4), "RX SMB0 retains the locked mailbox's message");
            Equal(0x21760000, bus.ReadDoubleWord(address + classicRx0 + 8), "RX SMB0 retains payload until move-in");
            Equal(secondRxID << 18, bus.ReadDoubleWord(address + classicRx1 + 4), "the next reception uses the other SMB");
            Equal(0x44550000, bus.ReadDoubleWord(address + classicRx1 + 8), "RX SMB1 holds the second frame");
            bus.WriteDoubleWord(address + classicRx0 + 8, 0x87210000);
            bus.ReadDoubleWord(address + 8); // Release the locked Rx mailbox after editing the held SMB in Freeze.
            Equal(0x87210000, bus.ReadDoubleWord(firstRx + 8), "move-in copies the held serial RAM into the mailbox");

            can.Reset();
            var fdFrozen = bus.ReadDoubleWord(mcr) | fdEnable;
            bus.WriteDoubleWord(mcr, fdFrozen);
            bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | writeMemoryInFreeze | (1u << 12));
            bus.WriteDoubleWord(address + 4, 0x01320004);
            bus.WriteDoubleWord(address + 0xc00, 3u << 16);
            bus.WriteDoubleWord(mcr, fdFrozen & ~halt);
            bus.WriteDoubleWord(mailbox + 4, txID << 18);
            for(var i = 0u; i < 16; i++)
            {
                bus.WriteDoubleWord(mailbox + 8 + 4 * i, 0x10203040 + i);
            }
            bus.WriteDoubleWord(mailbox, 0x8c0f0000);
            RunFor(1_800_000);
            Equal(2, (uint)sent.Count, "the 64-byte CAN FD frame reaches the bus");
            Equal(0x4f, sent[1].Data[63], "the last byte is transmitted from the final FD word");
            var fdPayload = new byte[64];
            fdPayload[63] = 0xd8;
            can.OnFrameReceived(new CANMessageFrame(firstRxID, fdPayload, fdFormat: true));
            bus.WriteDoubleWord(mcr, fdFrozen);
            Equal(txID << 18, bus.ReadDoubleWord(address + fdTx + 4), "the FD TX SMB has a separate header");
            Equal(0x1020304f, bus.ReadDoubleWord(address + fdTx + 68), "the FD TX SMB holds 64 payload bytes");
            Equal(0xd8, bus.ReadDoubleWord(address + fdRx0 + 68), "the FD RX SMB holds the final payload byte");
            Equal(0x972d0000, bus.ReadDoubleWord(address + classicTx + 8), "FD operation preserves the separate classical RAM");
            Console.WriteLine("IPK FlexCAN serial message buffer checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANSerialBufferECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var timer = address + 8;
            var control2 = address + 0x34;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var report = address + 0xaf0;
            var raw = address + 0xaf4;
            var status = address + 0xafc;
            const uint halt = 1u << 28, freezeAck = 1u << 24, fdEnable = 1u << 11, rxEmpty = 4u << 24;
            const uint writeRAM = 1u << 28, configWrites = 1u << 29;
            const uint hostInjection = 1u << 15, internalInjection = 1u << 14, extendInjection = 1u << 13, freezeOnError = 1u << 7;
            const uint correctable = 1u << 16, internalError = 1u << 18, uncorrectable = 1u << 24;
            const uint host = 4u << 16, moveIn = 1u << 16, identifier = 0x123, serialRAM = 0x530;
            const uint internalOverrun = 1u << 2;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            foreach(var (fd, window, slotSize, dataOffset, payloadLength) in new (bool, ulong, uint, uint, int)[]
            {
                (false, 0xac0, 16, 8, 8),
                (true, 0xf70, 72, 68, 64),
            })
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address) | (fd ? fdEnable : 0);
                bus.WriteDoubleWord(address, frozen);
                var control = bus.ReadDoubleWord(control2) | configWrites;
                bus.WriteDoubleWord(control2, control | writeRAM);
                bus.WriteDoubleWord(memoryControl, 0);
                if(fd)
                {
                    bus.WriteDoubleWord(address + 0xc00, 3u << 16);
                }
                var physical = serialRAM + slotSize + dataOffset;
                var word = address + window + dataOffset;
                const uint data = 0x11223344;
                bus.WriteDoubleWord(word, data);
                bus.WriteDoubleWord(injectionAddress, physical);
                bus.WriteDoubleWord(dataPattern, 1);
                bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                Equal(data & 0xff, bus.ReadByte(word), "the raw receive SMB aperture corrects its selected byte");
                Equal(host | physical, bus.ReadDoubleWord(report), "the raw aperture reports the physical serial RAM address");
                Equal(data ^ 1, bus.ReadDoubleWord(raw), "the host report contains the flipped serial word");
                bus.WriteDoubleWord(control2, control);
                bus.WriteDoubleWord(status, correctable);
                bus.WriteDoubleWord(memoryControl, 0);
                bus.WriteDoubleWord(address, frozen & ~halt);

                var payload = new byte[payloadLength];
                Array.Fill(payload, (byte)0xa5);
                ReceiveLocked(payload);
                bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                bus.ReadDoubleWord(timer);
                Equal(moveIn | physical, bus.ReadDoubleWord(report), "unlocking reports the failing serial payload word as move-in");
                Equal(0xa5a5a5a4, bus.ReadDoubleWord(raw), "move-in reports the flipped payload before correction");
                Equal(correctable, bus.ReadDoubleWord(status), "the move-in raises the correctable flag");
                Equal(1, bus.ReadDoubleWord(flags) & 1, "correction lets the mailbox complete");
                Equal(0xa5a5a5a5, bus.ReadDoubleWord(mailbox + dataOffset), "corrected serial payload reaches the mailbox");

                Array.Fill(payload, (byte)0x5a);
                ReceiveLocked(payload);
                bus.WriteDoubleWord(dataPattern, 3);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError | freezeOnError);
                bus.ReadDoubleWord(timer);
                Equal(uncorrectable | moveIn | physical, bus.ReadDoubleWord(report), "the late SMB word reports its uncorrectable move-in");
                Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "a serial read fault requests Freeze");
                Equal(0, bus.ReadDoubleWord(flags) & 1, "a failed copy cannot publish a receive flag");
                Equal(0xa5a5a5a5, bus.ReadDoubleWord(mailbox + dataOffset), "a failed copy leaves the previous payload intact");
                Equal(rxEmpty, bus.ReadDoubleWord(mailbox) & (15u << 24), "a late source fault leaves the destination metadata intact");

                ReceiveLocked(payload);
                bus.WriteDoubleWord(memoryControl, internalInjection | extendInjection | internalError);
                bus.ReadDoubleWord(timer);
                var burstOffset = dataOffset & ~7u;
                Equal(uncorrectable | moveIn | (physical & ~7u), bus.ReadDoubleWord(report), "extended injection reports the first word of the serial burst");
                Equal(internalError | internalOverrun, bus.ReadDoubleWord(status), "both serial payload words contribute to FANCEIOF");
                Equal(1, bus.ReadDoubleWord(flags) & 1, "without Freeze the corrupted copy still completes");
                Equal(0x5a5a5a59, bus.ReadDoubleWord(mailbox + burstOffset), "extended injection corrupts the low word");
                Equal(0x5a5a5a59, bus.ReadDoubleWord(mailbox + burstOffset + 4), "extended injection corrupts the high word");

                ReceiveLocked(payload);
                var serialIdentifier = serialRAM + slotSize + 4;
                bus.WriteDoubleWord(injectionAddress, serialIdentifier);
                bus.WriteDoubleWord(dataPattern, 3u << 18);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
                bus.ReadDoubleWord(timer);
                Equal(uncorrectable | moveIn | serialIdentifier, bus.ReadDoubleWord(report), "metadata reports the upper word of the serial header");
                Equal((identifier ^ 3) << 18, bus.ReadDoubleWord(mailbox + 4), "a fault in the serial header alters the ID copied to the selected mailbox");
                Equal(0x5a5a5a5a, bus.ReadDoubleWord(mailbox + dataOffset), "a header fault does not corrupt the payload");

                void ReceiveLocked(byte[] bytes)
                {
                    bus.WriteDoubleWord(memoryControl, 0);
                    bus.WriteDoubleWord(status, correctable | internalError | internalOverrun);
                    bus.WriteDoubleWord(address, frozen & ~halt);
                    bus.WriteDoubleWord(flags, 1);
                    bus.WriteDoubleWord(mailbox + 4, identifier << 18);
                    bus.WriteDoubleWord(mailbox, rxEmpty);
                    bus.ReadDoubleWord(mailbox);
                    can.OnFrameReceived(new CANMessageFrame(identifier, bytes, fdFormat: fd));
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "the locked mailbox defers reading the serial buffer for move-in");
                }
            }
            Console.WriteLine("IPK FlexCAN serial buffer ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANFIFOSerialECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var control2 = address + 0x34;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var report = address + 0xaf0;
            var raw = address + 0xaf4;
            var status = address + 0xafc;
            const uint halt = 1u << 28, freezeAck = 1u << 24, enableLegacyFifo = 1u << 29, enableFD = 1u << 11;
            const uint internalInjection = 1u << 14, freezeOnError = 1u << 7;
            const uint correctable = 1u << 16, internalError = 1u << 18, uncorrectable = 1u << 24;
            const uint moveIn = 1u << 16, frameId = 0x123;
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);

            foreach(var fd in new[] { false, true })
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address) | (fd ? enableFD : enableLegacyFifo);
                var fifo = fd ? address + 0x2000 : address + Mailbox0;
                var fifoStatus = address + (fd ? 0xc14 : InterruptFlag1);
                var available = fd ? 1u << 28 : 1u << 5;
                var serialAddress = fd ? 0x578u : 0x540u;
                var dataOffset = fd ? 68u : 12u;
                var physical = serialAddress + dataOffset;
                var payload = new byte[fd ? 64 : 8];
                Array.Fill(payload, (byte)0xa5);
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | (1u << 29) | (1u << 12));
                bus.WriteDoubleWord(memoryControl, 0);
                if(fd)
                {
                    bus.WriteDoubleWord(address + 0xc0c, 1u << 31);
                    bus.WriteDoubleWord(address + 0x3000, (frameId << 16) | 0xfff);
                }
                else
                {
                    bus.WriteDoubleWord(address + 0x48, uint.MaxValue);
                    bus.WriteDoubleWord(address + LegacyFilter0, frameId << 19);
                }
                bus.WriteDoubleWord(address, frozen & ~halt);

                bus.WriteDoubleWord(injectionAddress, physical);
                bus.WriteDoubleWord(dataPattern, 1);
                bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                can.OnFrameReceived(new CANMessageFrame(frameId, payload, fdFormat: fd));
                Equal(moveIn | physical, bus.ReadDoubleWord(report), "the FIFO move-in checks the selected RX SMB word");
                Equal(0xa5a5a5a4, bus.ReadDoubleWord(raw), "the move-in reports the word before correction");
                Equal(correctable, bus.ReadDoubleWord(status), "the transfer reports a corrected error");
                Equal(available, bus.ReadDoubleWord(fifoStatus) & available, "the corrected frame reaches the FIFO");
                Equal(0xa5a5a5a5, bus.ReadDoubleWord(fifo + dataOffset), "the selected FIFO contains corrected payload bytes");

                Array.Fill(payload, (byte)0x5a);
                bus.WriteDoubleWord(status, correctable);
                bus.WriteDoubleWord(dataPattern, 3);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError | freezeOnError);
                can.OnFrameReceived(new CANMessageFrame(frameId, payload, fdFormat: fd));
                Equal(uncorrectable | moveIn | physical, bus.ReadDoubleWord(report), "an uncorrectable read is reported as FIFO move-in");
                Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "a fatal move-in freezes the controller");
                Equal(0xa5a5a5a5, bus.ReadDoubleWord(fifo + dataOffset), "a fault does not alter the previous frame at the head");
                bus.WriteDoubleWord(fifoStatus, available);
                Equal(0, bus.ReadDoubleWord(fifoStatus) & available, "the faulted frame did not enter the FIFO behind the first frame");

                bus.WriteDoubleWord(status, internalError);
                bus.WriteDoubleWord(injectionAddress, serialAddress + 4);
                bus.WriteDoubleWord(dataPattern, 3u << 18);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
                bus.WriteDoubleWord(address, frozen & ~halt);
                can.OnFrameReceived(new CANMessageFrame(frameId, payload, fdFormat: fd));
                Equal(available, bus.ReadDoubleWord(fifoStatus) & available, "without Freeze the filter match survives the faulted copy");
                Equal((frameId ^ 3) << 18, bus.ReadDoubleWord(fifo + 4), "the corrupted ID is copied into the FIFO without rematching");
                Equal(0x5a5a5a5a, bus.ReadDoubleWord(fifo + dataOffset), "a header fault leaves the payload intact");
                Equal(0, bus.ReadDoubleWord(fd ? fifo + 0x48 : address + 0x4c), "the filter hit belongs to the original frame");

                if(!fd)
                {
                    bus.WriteDoubleWord(fifoStatus, available);
                    bus.WriteDoubleWord(status, internalError);
                    bus.WriteDoubleWord(memoryControl, 0);
                    var heldMailbox = address + Mailbox0 + 8 * MailboxStride;
                    const uint heldId = 0x555, heldFlag = 1u << 8;
                    bus.WriteDoubleWord(heldMailbox + 4, heldId << 18);
                    bus.WriteDoubleWord(heldMailbox, 4u << 24);
                    bus.ReadDoubleWord(heldMailbox);
                    can.OnFrameReceived(new CANMessageFrame(heldId, new byte[] { 0x7e }));
                    Equal(0, bus.ReadDoubleWord(fifoStatus) & (available | heldFlag), "the locked mailbox holds the first SMB");

                    var secondPhysical = serialAddress + 16 + dataOffset;
                    bus.WriteDoubleWord(injectionAddress, secondPhysical);
                    bus.WriteDoubleWord(dataPattern, 1);
                    bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                    can.OnFrameReceived(new CANMessageFrame(frameId, payload));
                    Equal(moveIn | secondPhysical, bus.ReadDoubleWord(report), "FIFO move-in reads the second SMB while the first is held");
                    Equal(available, bus.ReadDoubleWord(fifoStatus) & (available | heldFlag), "the independent FIFO transfer completes");
                    bus.ReadDoubleWord(address + 8);
                    Equal(heldFlag, bus.ReadDoubleWord(fifoStatus) & heldFlag, "the original mailbox still receives after unlocking");
                    Equal(0x7e000000, bus.ReadDoubleWord(heldMailbox + 8), "the two serial buffers retain independent payloads");
                }
            }
            Console.WriteLine("IPK FlexCAN FIFO serial ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANReceiveRAMInitialization(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            const uint halt = 1u << 28, writeMemoryInFreeze = 1u << 28, legacyFIFO = 1u << 29;
            const uint fifoAvailable = 1u << 5;
            const ulong filterHitRAM = 0xa80, mailboxMaskRAM = 0xaa0, fifoMaskRAM = 0xaa4;
            var maskRegisters = new (ulong RAM, ulong Register)[]
            {
                (mailboxMaskRAM, 0x10), (fifoMaskRAM, 0x48), (0xaa8, 0x14), (0xaac, 0x18),
            };

            StartFxosc(bus);
            foreach(var instance in Instances)
            {
                var address = instance.BaseAddress;
                var clock = IPCBase + 4 * instance.ClockIndex;
                var mcr = address + ModuleConfiguration;
                var ctrl2 = address + 0x34;
                bus.WriteDoubleWord(clock, ClockEnable);
                var frozen = bus.ReadDoubleWord(mcr);
                var control = bus.ReadDoubleWord(ctrl2);

                foreach(var (ram, register) in maskRegisters)
                {
                    var original = 0x11223300u | (uint)register;
                    bus.WriteDoubleWord(address + register, original);
                    bus.WriteDoubleWord(address + ram, 0);
                    Equal(original, bus.ReadDoubleWord(address + ram), "RAM reads mirror the receive mask and locked writes are ignored");
                }

                bus.WriteDoubleWord(ctrl2, control | writeMemoryInFreeze);
                foreach(var (ram, register) in maskRegisters)
                {
                    bus.WriteDoubleWord(address + ram, MaskPattern);
                    Equal(MaskPattern, bus.ReadDoubleWord(address + register), "initialization write changes the canonical receive mask");
                }
                CompleteSoftwareReset(bus, mcr, frozen);
                foreach(var (ram, register) in maskRegisters)
                {
                    Equal(MaskPattern, bus.ReadDoubleWord(address + register), $"SOFTRST preserves the receive mask at 0x{register:x}");
                    Equal(MaskPattern, bus.ReadDoubleWord(address + ram), $"SOFTRST preserves the shared receive mask RAM at 0x{ram:x}");
                }
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                bus.WriteDoubleWord(address + mailboxMaskRAM, 0);
                Equal(MaskPattern, bus.ReadDoubleWord(address + 0x10), "WRMFRZ cannot write the RAM in Normal mode");
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(mcr, frozen | legacyFIFO);
                Equal(legacyFIFO, bus.ReadDoubleWord(mcr) & legacyFIFO, "the legacy FIFO is enabled while frozen");
                bus.WriteDoubleWord(address + fifoMaskRAM, 0);
                Equal(MaskPattern, bus.ReadDoubleWord(address + 0x48), "RFEN prevents the initialization write");
            }

            var first = Instances[0];
            var baseAddress = first.BaseAddress;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var moduleConfiguration = baseAddress + ModuleConfiguration;
            var flags = baseAddress + InterruptFlag1;
            var configuration = bus.ReadDoubleWord(moduleConfiguration) & ~legacyFIFO;
            bus.WriteDoubleWord(moduleConfiguration, configuration);
            bus.WriteDoubleWord(first.RxMuxRegister, (uint)first.RxMuxFunction << 8);
            bus.WriteDoubleWord(baseAddress + fifoMaskRAM, 0xfff80000);
            for(var i = 0u; i < 6; i++)
            {
                var hit = baseAddress + filterHitRAM + 4 * i;
                bus.WriteDoubleWord(hit, 0x55);
                Equal(0x55, bus.ReadDoubleWord(hit), "each RXFIR storage word is writable during initialization");
                bus.WriteDoubleWord(hit, 0);
            }

            for(var i = 0u; i < 8; i++)
            {
                bus.WriteDoubleWord(baseAddress + LegacyFilter0 + 4 * i, (0x321 + i) << 19);
            }
            bus.WriteDoubleWord(moduleConfiguration, (configuration | legacyFIFO) & ~halt);
            can.OnFrameReceived(new CANMessageFrame(0x370, new byte[] { 0xb0 }));
            Equal(0, bus.ReadDoubleWord(flags) & fifoAvailable, "the FIFO rejects an unmatched ID using the initialized mask");

            can.OnFrameReceived(new CANMessageFrame(0x323, new byte[] { 0x23 }));
            can.OnFrameReceived(new CANMessageFrame(0x325, new byte[] { 0x25 }));
            Equal(fifoAvailable, bus.ReadDoubleWord(flags) & fifoAvailable, "the configured filter accepts both matching frames");
            Equal(2, bus.ReadDoubleWord(baseAddress + filterHitRAM), "the first frame fills raw hit slot zero");
            Equal(4, bus.ReadDoubleWord(baseAddress + filterHitRAM + 4), "the second frame fills raw hit slot one");
            Equal(2, bus.ReadDoubleWord(baseAddress + 0x4c), "RXFIR shows the head's filter hit");
            bus.WriteDoubleWord(flags, fifoAvailable);
            Equal(4, bus.ReadDoubleWord(baseAddress + 0x4c), "RXFIR advances with the FIFO");
            Equal(2, bus.ReadDoubleWord(baseAddress + filterHitRAM), "the consumed slot retains its memory contents");
            bus.WriteDoubleWord(flags, fifoAvailable);
            for(var i = 2u; i <= 6; i++)
            {
                can.OnFrameReceived(new CANMessageFrame(0x321 + i, new byte[] { (byte)i }));
                bus.WriteDoubleWord(flags, fifoAvailable);
            }
            Equal(6, bus.ReadDoubleWord(baseAddress + filterHitRAM), "the seventh frame wraps back to raw hit slot zero");
            Console.WriteLine("IPK FlexCAN receive RAM initialization checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANTransmitArbitrationECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox0 = address + Mailbox0;
            var mailbox1 = mailbox0 + MailboxStride;
            var flags = address + InterruptFlag1;
            var control2 = address + 0x34;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var reportAddress = address + 0xaf0;
            var reportData = address + 0xaf4;
            var status = address + 0xafc;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint halt = 1u << 28, freezeAck = 1u << 24, configWriteEnable = 1u << 29;
            const uint internalInjection = 1u << 14, freezeOnError = 1u << 7, loopback = 1u << 12;
            const uint correctable = 1u << 16, internalUncorrectable = 1u << 18, uncorrectableReport = 1u << 24;
            const uint arbitration = 2u << 16, statusFlags = 0x000d000d;
            const uint firstID = 0x100, secondID = 0x200, txOneByte = 0x0c010000;
            var frames = new List<CANMessageFrame>();
            can.FrameSent += frames.Add;

            void ArmMailboxes()
            {
                bus.WriteDoubleWord(mailbox0 + 4, firstID << 18);
                bus.WriteDoubleWord(mailbox0 + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox0, txOneByte);
                bus.WriteDoubleWord(mailbox1 + 4, secondID << 18);
                bus.WriteDoubleWord(mailbox1 + 8, 0x5a000000);
                bus.WriteDoubleWord(mailbox1, txOneByte);
            }

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004);
            var frozen = bus.ReadDoubleWord(mcr);
            var normal = frozen & ~halt;
            bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | configWriteEnable);
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(mcr, normal);
            WaitForBusIntegration();

            bus.WriteDoubleWord(clock, 0);
            ArmMailboxes();
            bus.WriteDoubleWord(injectionAddress, (uint)MailboxStride + 4);
            bus.WriteDoubleWord(dataPattern, 3u << 27);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable | freezeOnError);
            RunFor(10_000);
            Equal(0, bus.ReadDoubleWord(status), "the stopped protocol clock cannot perform arbitration");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(10_000);
            Equal(internalUncorrectable, bus.ReadDoubleWord(status), "a contender's identifier faults during arbitration");
            Equal(uncorrectableReport | arbitration | ((uint)MailboxStride + 4), bus.ReadDoubleWord(reportAddress), "the report identifies TX arbitration before move-out");
            Equal((secondID << 18) ^ (3u << 27), bus.ReadDoubleWord(reportData), "the arbitration report contains the damaged contender ID");
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "uncorrectable arbitration enters Freeze");
            Equal(0, bus.ReadDoubleWord(flags) & 3, "the arbitration error leaves both transmit flags clear");
            Equal(0, (uint)frames.Count, "no contender reaches the wire when the scan fails");
            Equal(txOneByte, bus.ReadDoubleWord(mailbox0), "the previously selected mailbox remains armed");
            Equal(txOneByte, bus.ReadDoubleWord(mailbox1), "the faulted contender also remains armed");
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(status, statusFlags);
            bus.WriteDoubleWord(mcr, normal);
            RunFor(330_000);
            Equal(2, (uint)frames.Count, "both contenders send after leaving Freeze");
            Equal(firstID, frames[0].Id, "recovery honors the original priority");

            bus.WriteDoubleWord(flags, 3);
            frames.Clear();
            bus.WriteDoubleWord(injectionAddress, 4);
            bus.WriteDoubleWord(dataPattern, 3u << 27);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable);
            ArmMailboxes();
            RunFor(330_000);
            Equal(2, (uint)frames.Count, "uncorrectable metadata can be used when Freeze is disabled");
            Equal(secondID, frames[0].Id, "damaged identifier lowers the first mailbox's priority");
            Equal(firstID ^ 0x600, frames[1].Id, "move-out uses the damaged identifier too");
            Equal(firstID << 18, bus.ReadDoubleWord(mailbox0 + 4), "injection does not rewrite the stored ID");
            Equal(uncorrectableReport | arbitration | 4, bus.ReadDoubleWord(reportAddress), "move-out leaves the first arbitration fault in the report");

            frames.Clear();
            bus.WriteDoubleWord(status, statusFlags);
            bus.WriteDoubleWord(mailbox0, txOneByte);
            can.QueueReplayFrame("300#0011223344556677");
            can.QueueReplayFrame("300#0011223344556677");
            RunFor(25_000);
            Equal(0, (uint)frames.Count, "the damaged ID loses arbitration to the first host frame");
            bus.WriteDoubleWord(memoryControl, 0);
            RunFor(370_000);
            Equal(1, (uint)frames.Count, "the next arbitration uses the unmodified ID after injection is disabled");
            Equal(firstID, frames[0].Id, "the recovered mailbox transmits its original ID");
            RunFor(350_000);

            bus.WriteDoubleWord(status, statusFlags);
            bus.WriteDoubleWord(flags, 3);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004 | loopback);
            bus.WriteDoubleWord(address + 0x10, 0x1fffffffu); // Compare the identifiers of looped-back frames.
            bus.WriteDoubleWord(dataPattern, 1u << 27);
            bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
            var loopbackRx = mailbox1 + MailboxStride;
            bus.WriteDoubleWord(loopbackRx + 4, firstID << 18);
            bus.WriteDoubleWord(loopbackRx, 4u << 24);
            bus.WriteDoubleWord(mcr, normal);
            ArmMailboxes();
            RunFor(330_000);
            Equal(7, bus.ReadDoubleWord(flags) & 7, "local loopback completes both TX mailboxes and the matching RX mailbox");
            Equal(0xa5000000, bus.ReadDoubleWord(loopbackRx + 8), "loopback ECC correction preserves the identifier used for matching");
            Equal(correctable, bus.ReadDoubleWord(status) & correctable, "the loopback scan and copy report a correctable error");
            Console.WriteLine("IPK FlexCAN transmit arbitration ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANReceiveMailboxECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox = address + Mailbox0 + MailboxStride;
            var flags = address + InterruptFlag1;
            var timer = address + 8;
            var control2 = address + 0x34;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var reportAddress = address + 0xaf0;
            var reportData = address + 0xaf4;
            var status = address + 0xafc;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint halt = 1u << 28, freezeAck = 1u << 24, configWriteEnable = 1u << 29;
            const uint internalInjection = 1u << 14, freezeOnError = 1u << 7, legacyFIFO = 1u << 29;
            const uint correctable = 1u << 16, internalUncorrectable = 1u << 18, uncorrectableReport = 1u << 24;
            const uint receiveMatching = 3u << 16, receiveMoveIn = 1u << 16, id = 0x123, empty = 4u << 24;
            const uint mailboxFlag = 1u << 1, rxIdentifierOffset = (uint)MailboxStride + 4;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(mcr);
            var normal = frozen & ~halt;
            bus.WriteDoubleWord(address + 4, 0x01320004);
            bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | configWriteEnable);
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
            bus.WriteDoubleWord(injectionAddress, rxIdentifierOffset);
            bus.WriteDoubleWord(dataPattern, 1u << 18);
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(mcr, normal);
            WaitForBusIntegration();

            bus.ReadDoubleWord(mailbox); // Lock C/S so the matching and move-in reads are observable separately.
            can.OnFrameReceived(new CANMessageFrame(id, new byte[] { 0xa5 }));
            Equal(correctable, bus.ReadDoubleWord(status), "correctable error in the receive ID is detected during matching");
            Equal(receiveMatching | rxIdentifierOffset, bus.ReadDoubleWord(reportAddress), "SAID identifies receive matching");
            Equal((id ^ 1u) << 18, bus.ReadDoubleWord(reportData), "the matching report contains the raw ID");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "locked mailbox postpones publishing the frame");
            bus.WriteDoubleWord(status, correctable);
            bus.ReadDoubleWord(timer);
            Equal(receiveMoveIn | rxIdentifierOffset, bus.ReadDoubleWord(reportAddress), "unlocking the mailbox performs a separate move-in read");
            Equal(correctable, bus.ReadDoubleWord(status), "move-in reports the error independently");
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "corrected match completes reception");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "corrected receive metadata preserves the payload");
            bus.WriteDoubleWord(flags, mailboxFlag);
            bus.WriteDoubleWord(status, correctable);

            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable | freezeOnError);
            bus.WriteDoubleWord(dataPattern, 3u << 18);
            can.QueueReplayFrame("123#11");
            RunFor(150_000);
            Equal(internalUncorrectable, bus.ReadDoubleWord(status), "uncorrectable matching read latches FANCEIF");
            Equal(uncorrectableReport | receiveMatching | rxIdentifierOffset, bus.ReadDoubleWord(reportAddress), "fault identifies receive matching");
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "matching error requests Freeze");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "matching abort leaves the RX flag clear");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "matching abort preserves the previous message");

            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(status, internalUncorrectable);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(mcr, normal);
            bus.ReadDoubleWord(mailbox);
            can.OnFrameReceived(new CANMessageFrame(id, new byte[] { 0x22 }));
            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable | freezeOnError);
            bus.ReadDoubleWord(timer);
            Equal(uncorrectableReport | receiveMoveIn | rxIdentifierOffset, bus.ReadDoubleWord(reportAddress), "late injection is reported during move-in");
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "move-in error requests Freeze");
            Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, "faulted move-in does not complete reception");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "faulted move-in preserves mailbox data");

            bus.WriteDoubleWord(status, internalUncorrectable);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable);
            bus.WriteDoubleWord(mcr, normal);
            can.OnFrameReceived(new CANMessageFrame(id ^ 3, new byte[] { 0x2c }));
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "with Freeze disabled, matching uses the uncorrected identifier");
            Equal(0x2c000000, bus.ReadDoubleWord(mailbox + 8), "the frame admitted by the corrupted ID reaches the mailbox");
            Equal(internalUncorrectable | (1u << 2), bus.ReadDoubleWord(status), "the second uncorrectable access sets FANCEIOF");
            Equal(uncorrectableReport | receiveMatching | rxIdentifierOffset, bus.ReadDoubleWord(reportAddress), "move-in preserves the first uncorrectable report");

            bus.WriteDoubleWord(flags, mailboxFlag);
            bus.WriteDoubleWord(status, internalUncorrectable | (1u << 2));
            bus.WriteDoubleWord(mcr, frozen | legacyFIFO);
            bus.WriteDoubleWord(address + 0x48, 0xfff80000); // RXFGMASK for standard format A identifiers.
            bus.WriteDoubleWord(address + LegacyFilter0, id << 19);
            bus.WriteDoubleWord(injectionAddress, (uint)(LegacyFilter0 - Mailbox0));
            bus.WriteDoubleWord(dataPattern, 1u << 19);
            bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
            bus.WriteDoubleWord(mcr, normal | legacyFIFO);
            can.OnFrameReceived(new CANMessageFrame(id, new byte[] { 0x37 }));
            Equal(correctable, bus.ReadDoubleWord(status), "legacy FIFO filter correction counts the 64-bit read once");
            Equal(receiveMatching | (uint)(LegacyFilter0 - Mailbox0), bus.ReadDoubleWord(reportAddress), "legacy filter error is reported as receive matching");
            Equal(1u << 5, bus.ReadDoubleWord(flags) & (1u << 5), "corrected legacy filter admits the frame");
            Equal(0x37000000, bus.ReadDoubleWord(address + Mailbox0 + 8), "legacy FIFO contains the matched frame");
            bus.WriteDoubleWord(flags, 1u << 5);
            bus.WriteDoubleWord(status, correctable);
            bus.WriteDoubleWord(injectionAddress, (uint)(LegacyFilter0 - Mailbox0) + 4);
            bus.WriteDoubleWord(dataPattern, 3u << 19);
            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable | freezeOnError);
            can.OnFrameReceived(new CANMessageFrame(id, new byte[] { 0x48 }));
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "fault in the upper half of the filter access requests Freeze");
            Equal(0, bus.ReadDoubleWord(flags) & (1u << 5), "a 64-bit filter read fails before accepting the lower match");
            Console.WriteLine("IPK FlexCAN receive mailbox ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANTransmitMailboxECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox = address + Mailbox0;
            var control2 = address + 0x34;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var reportAddress = address + 0xaf0;
            var reportData = address + 0xaf4;
            var reportSyndrome = address + 0xaf8;
            var status = address + 0xafc;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint halt = 1u << 28, freezeAck = 1u << 24, configWriteEnable = 1u << 29;
            const uint internalInjection = 1u << 14, extendInjection = 1u << 13, freezeOnError = 1u << 7;
            const uint correctable = 1u << 16, internalUncorrectable = 1u << 18, uncorrectableReport = 1u << 24;
            const uint correctableOverrun = 1u, internalOverrun = 1u << 2;
            const uint data = 0xa5443322, companion = 0x88776655;
            var frames = new List<CANMessageFrame>();
            can.FrameSent += frames.Add;

            bus.WriteDoubleWord(clock, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s.
            bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | configWriteEnable);
            bus.WriteDoubleWord(memoryControl, 0);
            bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
            bus.WriteDoubleWord(injectionAddress, 8);
            var normal = bus.ReadDoubleWord(mcr) & ~halt;
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox + 8, data);
            bus.WriteDoubleWord(mailbox + 12, companion);
            bus.WriteDoubleWord(mailbox, 0x0c010000);
            bus.WriteDoubleWord(dataPattern, 1u << 24); // Program injection after arming the mailbox.
            RunFor(30_000);
            Equal(0, bus.ReadDoubleWord(status), "gated controller has not performed the move-out");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(140_000);
            Equal(1, (uint)frames.Count, "correctable load still transmits");
            Equal(0xa5, frames[0].Data[0], "correction preserves the on-wire byte");
            Equal(correctable, bus.ReadDoubleWord(status), "move-out latches CEIF");
            Equal(1, can.CorrectableMemoryError.IsSet ? 1u : 0, "move-out asserts the correctable error output");
            Equal(8, bus.ReadDoubleWord(reportAddress), "RERRAR identifies the transmit move-out and RAM word");
            Equal(data ^ (1u << 24), bus.ReadDoubleWord(reportData), "RERRDR captures data before correction");
            Equal(0x9c808080, bus.ReadDoubleWord(reportSyndrome), "all four byte lanes participate in move-out ECC");
            Equal(data, bus.ReadDoubleWord(mailbox + 8), "internal injection does not change CPU data or stored RAM");
            bus.WriteDoubleWord(status, correctable);

            bus.WriteDoubleWord(memoryControl, internalInjection | internalUncorrectable);
            bus.WriteDoubleWord(dataPattern, 3u << 24);
            bus.WriteDoubleWord(mailbox, 0x0c010000);
            RunFor(140_000);
            Equal(2, (uint)frames.Count, "NCE with freeze disabled still reaches the bus");
            Equal(0xa6, frames[1].Data[0], "the uncorrectable byte is transmitted unchanged by ECC");
            Equal(internalUncorrectable, bus.ReadDoubleWord(status), "NCE latches the internal-access flag");
            Equal(uncorrectableReport | 8, bus.ReadDoubleWord(reportAddress), "NCE report identifies transmit move-out");
            bus.WriteDoubleWord(status, internalUncorrectable);

            bus.WriteDoubleWord(injectionAddress, 12);
            bus.WriteDoubleWord(memoryControl, internalInjection | extendInjection | internalUncorrectable);
            bus.WriteDoubleWord(mailbox, 0x0c050000);
            RunFor(180_000);
            Equal(3, (uint)frames.Count, "the 64-bit move-out transmits once");
            Equal(0xa6, frames[2].Data[0], "EXTERRIE injects into the complementary word");
            Equal(0x8b, frames[2].Data[4], "EXTERRIE also injects into the addressed word");
            Equal(internalUncorrectable | internalOverrun, bus.ReadDoubleWord(status), "both words of the 64-bit access contribute to FANCEIOF");
            bus.WriteDoubleWord(status, internalUncorrectable | internalOverrun);

            bus.WriteDoubleWord(memoryControl, internalInjection | extendInjection | internalUncorrectable | freezeOnError);
            bus.WriteDoubleWord(address + InterruptFlag1, 1);
            bus.WriteDoubleWord(mailbox, 0x0c050000);
            RunFor(140_000);
            Equal(3, (uint)frames.Count, "freeze on NCE prevents the frame from reaching the bus");
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "FRZACK is asserted after the internal read error");
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "a blocked move-out has no TX completion flag");
            Equal(0xc, (bus.ReadDoubleWord(mailbox) >> 24) & 0xf, "the failed mailbox remains armed");
            Equal(uncorrectableReport | 8, bus.ReadDoubleWord(reportAddress), "EXTERRIE also checks the lower word");
            Equal(1, can.InternalNonCorrectableMemoryError.IsSet ? 1u : 0, "NCE asserts the internal error output");
            bus.WriteDoubleWord(memoryControl, freezeOnError);
            bus.WriteDoubleWord(mcr, normal);
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "FANCEIF holds Freeze while recovery is pending");
            bus.WriteDoubleWord(status, internalUncorrectable | internalOverrun);
            bus.WriteDoubleWord(mcr, normal);
            WaitForBusIntegration();
            // One arbitration bit and 84 bits through EOF for 123#A544332288 at 500 kbit/s.
            RunFor(170_000 - 1);
            Equal(3, (uint)frames.Count, "the retry waits for synchronization and the full frame");
            RunFor(1);
            Equal(4, (uint)frames.Count, "after clearing FANCEIF, the armed mailbox transmits once");
            Equal(0, can.InternalNonCorrectableMemoryError.IsSet ? 1u : 0, "W1C lowers the internal error output");
            Equal(0xa5, frames[3].Data[0], "retry sees the original data after injection is disabled");
            bus.WriteDoubleWord(memoryControl, internalInjection | extendInjection | correctable);
            bus.WriteDoubleWord(dataPattern, 1u << 24);
            bus.WriteDoubleWord(mailbox, 0x0c050000);
            RunFor(180_000);
            Equal(5, (uint)frames.Count, "both corrected words reach the wire");
            Equal(0xa5, frames[4].Data[0], "the lower word is corrected");
            Equal(0x88, frames[4].Data[4], "the upper word is corrected");
            Equal(correctable | correctableOverrun, bus.ReadDoubleWord(status), "both words of the 64-bit access contribute to CEIOF");
            Equal(8, bus.ReadDoubleWord(reportAddress), "the correctable report also uses the lowest address");
            Console.WriteLine("IPK FlexCAN transmit mailbox ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANTransmitSerialECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var control2 = address + 0x34;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var memoryControl = address + 0xae0;
            var injectionAddress = address + 0xae4;
            var dataPattern = address + 0xae8;
            var report = address + 0xaf0;
            var raw = address + 0xaf4;
            var status = address + 0xafc;
            const uint halt = 1u << 28, freezeAck = 1u << 24, enableFD = 1u << 11, transmitting = 1u << 6;
            const uint internalInjection = 1u << 14, freezeOnError = 1u << 7;
            const uint correctable = 1u << 16, internalError = 1u << 18, uncorrectable = 1u << 24;
            const uint serialRAM = 0x530, id = 0x120, peerId = 0x122;
            const uint payload = 0xa5a5a5a5;
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);

            foreach(var (fd, payloadWord, length) in new[] { (false, 8u, 8), (true, 68u, 64) })
            {
                var frozen = Configure(fd);
                var physical = serialRAM + payloadWord;
                bus.WriteDoubleWord(injectionAddress, physical);
                bus.WriteDoubleWord(dataPattern, 1);
                bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                Arm(id, length);
                RunFor(1_800_000);
                Equal(physical, bus.ReadDoubleWord(report), "the fault is reported at the serial payload word, separately from the mailbox");
                Equal(payload ^ 1, bus.ReadDoubleWord(raw), "the report contains the serial data before correction");
                Equal(correctable, bus.ReadDoubleWord(status), "a serial error is corrected before encoding");
                Equal(1, (uint)sent.Count, "correction allows one frame onto the wire");
                Equal(0xa5, sent[0].Data[fd ? 63 : 3], "corrected bytes reach the wire");

                bus.WriteDoubleWord(status, correctable);
                bus.WriteDoubleWord(flags, 1);
                bus.WriteDoubleWord(dataPattern, 3);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError | freezeOnError);
                Arm(id, length);
                RunFor(200_000);
                Equal(uncorrectable | physical, bus.ReadDoubleWord(report), "an uncorrectable serial read reports the physical address");
                Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "the transmitter freezes on an uncorrectable serial word");
                Equal(0, bus.ReadDoubleWord(flags) & 1, "the affected frame does not complete");
                Equal(1, (uint)sent.Count, "the faulted frame does not reach the wire");

                bus.WriteDoubleWord(status, internalError);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
                bus.WriteDoubleWord(address, frozen & ~halt);
                RunFor(1_800_000);
                Equal(2, (uint)sent.Count, "with Freeze disabled the same mailbox transmits");
                Equal(0xa6, sent[1].Data[fd ? 63 : 3], "the wire uses the corrupted byte from the serial buffer");
                Equal(payload, bus.ReadDoubleWord(mailbox + payloadWord), "the injected serial read does not alter mailbox RAM");
            }

            foreach(var original in new[] { id, id ^ 3 })
            {
                Configure(false);
                bus.WriteDoubleWord(injectionAddress, serialRAM + 4);
                bus.WriteDoubleWord(dataPattern, 3u << 18);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
                Arm(original, 8);
                can.QueueReplayFrame($"{peerId:X3}#44");
                RunFor(10_000);
                var expectedId = original ^ 3;
                Equal(expectedId < peerId ? transmitting : 0, bus.ReadDoubleWord(address + 0x20) & transmitting,
                    "wire arbitration compares the identifier read from the serial buffer");
                RunFor(400_000);
                Equal(1, (uint)sent.Count, "the transmission completes across a competing replay frame");
                Equal(expectedId, sent[0].Id, "the transmitted identifier comes from the serial header");
                Equal(original << 18, bus.ReadDoubleWord(mailbox + 4), "the serial fault leaves the original mailbox identifier intact");
            }
            Console.WriteLine("IPK FlexCAN transmit serial ECC checks passed");
            Environment.ExitCode = 0;

            uint Configure(bool fd)
            {
                can.Reset();
                sent.Clear();
                can.SetHostAck(true);
                var frozen = bus.ReadDoubleWord(address) | (fd ? enableFD : 0);
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004);
                bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | (1u << 29) | (1u << 12));
                bus.WriteDoubleWord(memoryControl, 0);
                if(fd)
                {
                    bus.WriteDoubleWord(address + 0xc00, 3u << 16);
                }
                bus.WriteDoubleWord(address, frozen & ~halt);
                WaitForBusIntegration();
                return frozen;
            }

            void Arm(uint identifier, int length)
            {
                bus.WriteDoubleWord(mailbox + 4, identifier << 18);
                for(var offset = 0; offset < length; offset += sizeof(uint))
                {
                    bus.WriteDoubleWord(mailbox + 8 + (uint)offset, payload);
                }
                bus.WriteDoubleWord(mailbox, length == 64 ? 0x8c0f0000 : 0x0c080000);
            }
        }

        public static void CheckYuntuFlexCANHostMailboxECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            const uint configWriteEnable = 1u << 29, configLock = 1u << 31, configReset = 0x800c0080;
            const uint correctable = 1u << 16, hostUncorrectable = 1u << 19;
            const uint correctableOverrun = 1u, hostUncorrectableOverrun = 1u << 3;
            const uint hostInjection = 1u << 15, internalInjection = 1u << 14, eccDisable = 1u << 8, reportDisable = 1u << 9;
            const uint cpuAccess = 1u << 18, uncorrectableReport = 1u << 24;
            const uint originalData = 0x11223344;

            for(var number = 0; number < Instances.Length; number++)
            {
                var instance = Instances[number];
                var can = (YuntuFlexCAN)machine[$"sysbus.can{number}"];
                var address = instance.BaseAddress;
                var control2 = address + 0x34;
                var memoryControl = address + 0xae0;
                var injectionAddress = address + 0xae4;
                var dataPattern = address + 0xae8;
                var parityPattern = address + 0xaec;
                var reportAddress = address + 0xaf0;
                var reportData = address + 0xaf4;
                var reportSyndrome = address + 0xaf8;
                var status = address + 0xafc;
                var mailboxData = address + Mailbox0 + 8;
                var clock = IPCBase + 4 * instance.ClockIndex;

                bus.WriteDoubleWord(clock, ClockEnable);
                bus.WriteDoubleWord(mailboxData, originalData);
                bus.WriteDoubleWord(memoryControl, hostInjection);
                Equal(configReset & ~configLock, bus.ReadDoubleWord(memoryControl), "locked MECR allows only ECRWRDIS to change");
                bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | configWriteEnable);
                Equal(configReset, bus.ReadDoubleWord(memoryControl), "enabling configuration writes reinstates the lock");
                bus.WriteDoubleWord(memoryControl, hostInjection);
                Equal(configReset & ~configLock, bus.ReadDoubleWord(memoryControl), "unlocking MECR does not change its configuration");

                bus.WriteDoubleWord(injectionAddress, 0xffffc00b);
                Equal(8, bus.ReadDoubleWord(injectionAddress), "injection uses an aligned RAM byte address");
                bus.WriteDoubleWord(dataPattern, 0x101);
                bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                Equal(0, bus.ReadDoubleWord(mailboxData + 4), "a different RAM word is unaffected");
                Equal(0, bus.ReadDoubleWord(status), "unmatched address leaves status clear");
                Equal(originalData, bus.ReadDoubleWord(mailboxData), "one data bit in each of two bytes is corrected");
                Equal(cpuAccess | 8, bus.ReadDoubleWord(reportAddress), "report contains the CPU source and physical address");
                Equal(originalData ^ 0x101, bus.ReadDoubleWord(reportData), "report contains corrupted data before correction");
                Equal(0x80809c9c, bus.ReadDoubleWord(reportSyndrome), "word report contains four byte enables and both syndromes");
                Equal(correctable, bus.ReadDoubleWord(status), "correctable error is latched");
                Equal(1, can.CorrectableMemoryError.IsSet ? 1u : 0u, "the correctable interrupt is asserted");
                bus.WriteDoubleWord(memoryControl, hostInjection);
                Equal(0, can.CorrectableMemoryError.IsSet ? 1u : 0u, "masking the interrupt lowers the line");
                Equal(correctable, bus.ReadDoubleWord(status), "the interrupt mask preserves status");
                bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                Equal(1, can.CorrectableMemoryError.IsSet ? 1u : 0u, "unmasking pending status raises the line");
                Equal(0x44, bus.ReadByte(mailboxData), "a byte read also corrects its data");
                Equal(0x00001c9c, bus.ReadDoubleWord(reportSyndrome), "only the accessed byte has its byte enable set");
                Equal(correctable | correctableOverrun, bus.ReadDoubleWord(status), "another correctable error sets overrun");
                bus.WriteDoubleWord(status, correctable | correctableOverrun);
                bus.WriteDoubleWord(reportData, 0);
                Equal(0, bus.ReadDoubleWord(status), "writing ones clears status flags");
                Equal(0, can.CorrectableMemoryError.IsSet ? 1u : 0u, "clearing status lowers the interrupt");
                Equal(originalData ^ 0x101, bus.ReadDoubleWord(reportData), "writes to the report are ignored");

                bus.WriteDoubleWord(dataPattern, 0);
                bus.WriteDoubleWord(parityPattern, 0xe0e0e4e0);
                Equal(0x400, bus.ReadDoubleWord(parityPattern), "only five parity flip bits per byte are writable");
                Equal(0x33, bus.ReadByte(mailboxData + 1), "parity-bit corruption is corrected without changing data");
                Equal(0x8400, bus.ReadDoubleWord(reportSyndrome), "parity syndrome and the second byte enable are reported");
                bus.WriteDoubleWord(status, correctable);

                bus.WriteDoubleWord(parityPattern, 0);
                bus.WriteDoubleWord(dataPattern, 3);
                Equal(0x33, bus.ReadByte(mailboxData + 1), "uncorrectable bits outside the selected byte do not fail the read");
                Equal(0, bus.ReadDoubleWord(status), "an error outside the selected byte does not set flags");
                bus.WriteDoubleWord(memoryControl, hostInjection | reportDisable | hostUncorrectable);
                ExpectMailboxBusFault(() => bus.ReadDoubleWord(mailboxData));
                Equal(hostUncorrectable, bus.ReadDoubleWord(status), "RERRDIS leaves uncorrectable status active");
                Equal(1, can.HostNonCorrectableMemoryError.IsSet ? 1u : 0u, "host errors assert their own interrupt");
                Equal(0x8400, bus.ReadDoubleWord(reportSyndrome), "RERRDIS preserves the previous report");
                bus.WriteDoubleWord(status, hostUncorrectable);

                bus.WriteDoubleWord(memoryControl, hostInjection | hostUncorrectable);
                ExpectMailboxBusFault(() => bus.ReadByte(mailboxData));
                Equal(cpuAccess | uncorrectableReport | 8, bus.ReadDoubleWord(reportAddress), "uncorrectable CPU access appears in RERRAR");
                Equal(originalData ^ 3, bus.ReadDoubleWord(reportData), "uncorrectable report contains raw data");
                Equal(0x8a, bus.ReadDoubleWord(reportSyndrome), "two flipped bits have a non-correctable syndrome");
                bus.WriteDoubleWord(dataPattern, 5);
                ExpectMailboxBusFault(() => bus.ReadByte(mailboxData));
                Equal(hostUncorrectable | hostUncorrectableOverrun, bus.ReadDoubleWord(status), "a second fault sets the host overrun flag");
                Equal(originalData ^ 3, bus.ReadDoubleWord(reportData), "the first uncorrectable report survives overrun");

                bus.WriteDoubleWord(status, hostUncorrectable | hostUncorrectableOverrun);
                Equal(0, can.HostNonCorrectableMemoryError.IsSet ? 1u : 0u, "clearing status lowers the host error interrupt");

                bus.WriteDoubleWord(memoryControl, hostInjection | correctable | hostUncorrectable);
                bus.WriteDoubleWord(dataPattern, 0x0301);
                ExpectMailboxBusFault(() => bus.ReadDoubleWord(mailboxData));
                Equal(correctable | hostUncorrectable, bus.ReadDoubleWord(status), "errors of both classes in one word set both flags");
                Equal(1, can.CorrectableMemoryError.IsSet ? 1u : 0u, "the mixed read raises the correctable interrupt");
                Equal(1, can.HostNonCorrectableMemoryError.IsSet ? 1u : 0u, "the mixed read raises the host error interrupt");
                ExpectMailboxBusFault(() => bus.ReadDoubleWord(mailboxData));
                Equal(correctable | hostUncorrectable | correctableOverrun | hostUncorrectableOverrun,
                    bus.ReadDoubleWord(status), "repeated mixed errors set both overrun flags");
                bus.WriteDoubleWord(status, correctable | correctableOverrun);
                Equal(0, can.CorrectableMemoryError.IsSet ? 1u : 0u, "clearing correctable status lowers its interrupt");
                Equal(1, can.HostNonCorrectableMemoryError.IsSet ? 1u : 0u, "the host error interrupt stays asserted");
                bus.WriteDoubleWord(status, hostUncorrectable | hostUncorrectableOverrun);

                bus.WriteDoubleWord(memoryControl, hostInjection | eccDisable);
                bus.ReadDoubleWord(mailboxData);
                Equal(0, bus.ReadDoubleWord(status), "ECCDIS suppresses flags and bus errors");
                bus.WriteDoubleWord(memoryControl, internalInjection);
                Equal(originalData, bus.ReadDoubleWord(mailboxData), "internal injection does not affect CPU reads");
                bus.WriteDoubleWord(clock, ClockEnable | (1u << 1));
                Equal(configReset, bus.ReadDoubleWord(memoryControl), "IPC reset restores the MECR defaults");
                Equal(0, bus.ReadDoubleWord(reportAddress), "IPC reset clears the report");
                Equal(0, bus.ReadDoubleWord(status), "IPC reset clears ECC status");
            }
            var first = Instances[0];
            var baseAddress = first.BaseAddress;
            bus.WriteDoubleWord(IPCBase + 4 * first.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(baseAddress + 0x34, bus.ReadDoubleWord(baseAddress + 0x34) | configWriteEnable);
            bus.WriteDoubleWord(baseAddress + 0xae0, 0);
            bus.WriteDoubleWord(baseAddress + 0xae0, hostInjection);
            bus.WriteDoubleWord(baseAddress + 0xae4, 8);
            bus.WriteDoubleWord(baseAddress + 0xae8, 3);
            CheckMailboxGuestBusFault(machine, baseAddress + Mailbox0 + 8);
            Equal(hostUncorrectable, bus.ReadDoubleWord(baseAddress + 0xafc), "an unmasked CPU fault latches status independently of its IRQ mask");
            Console.WriteLine("IPK FlexCAN host mailbox ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANHostMailboxECCLock(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var faultingMailbox = mailbox + MailboxStride;
            var flags = address + InterruptFlag1;
            var errorStatus = address + 0xafc;
            const uint halt = 1u << 28, rxEmpty = 4u << 24, rxFull = 2u << 24, codeMask = 0xfu << 24;
            const uint allowErrorConfig = 1u << 29, hostInjection = 1u << 15, hostUncorrectable = 1u << 19;
            const uint frameId = 0x123, received = 1;
            const byte previousData = 0xa5, pendingData = 0x5a;

            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(address);
            bus.WriteDoubleWord(mailbox + 4, frameId << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(faultingMailbox, 0);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | allowErrorConfig);
            bus.WriteDoubleWord(address + 0xae0, 0);
            bus.WriteDoubleWord(address + 0xae0, hostInjection);
            bus.WriteDoubleWord(address + 0xae4, MailboxStride);
            bus.WriteDoubleWord(address + 0xae8, 3);
            bus.WriteDoubleWord(address, frozen & ~halt);

            can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { previousData }));
            Equal(rxFull, bus.ReadDoubleWord(mailbox) & codeMask, "a successful C/S read locks the received frame");
            bus.WriteDoubleWord(flags, received);
            can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { pendingData }));
            Equal(previousData, bus.ReadDoubleWord(mailbox + 8) >> 24, "the new frame remains pending while MB0 is locked");
            Equal(0, bus.ReadDoubleWord(flags) & received, "a pending frame leaves the cleared receive flag unchanged");

            CheckFailedRead(() => bus.ReadDoubleWord(faultingMailbox), "word");
            CheckFailedRead(() => bus.ReadByte(faultingMailbox), "byte");
            bus.ReadDoubleWord(address + 8);
            Equal(pendingData, bus.ReadDoubleWord(mailbox + 8) >> 24, "the successful TIMER read publishes the pending frame");
            Equal(received, bus.ReadDoubleWord(flags) & received, "publication raises the receive flag");

            Console.WriteLine("FlexCAN host ECC faults preserve the receive mailbox lock");
            Environment.ExitCode = 0;

            void CheckFailedRead(Action read, string width)
            {
                ExpectMailboxBusFault(read);
                Equal(hostUncorrectable, bus.ReadDoubleWord(errorStatus), $"the failed {width} read reports host ECC status");
                Equal(previousData, bus.ReadDoubleWord(mailbox + 8) >> 24, $"the failed {width} C/S read keeps MB0 locked");
                Equal(0, bus.ReadDoubleWord(flags) & received, $"the failed {width} C/S read leaves the receive flag clear");
                bus.WriteDoubleWord(errorStatus, hostUncorrectable);
            }
        }

        public static void CheckYuntuFlexCANReceiveMaskECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, individualMasks = 1u << 16, freezeAck = 1u << 24;
            const uint freezeEnable = 1u << 30, freezeStatus = freezeEnable | halt | freezeAck;
            const uint correctable = 1u << 16, internalError = 1u << 18, hostError = 1u << 19;
            const uint hostInjection = 1u << 15, internalInjection = 1u << 14, freezeOnError = 1u << 7;
            const uint host = 4u << 16, matching = 3u << 16, uncorrectable = 1u << 24;
            const uint physicalMasks = 0x400, frameId = 0x123, fullMask = 0x1ffc0000, fifoAvailable = 1u << 5;
            const uint writeConfig = 1u << 29, rxEmpty = 4u << 24;
            var otherIdentifier = new CANMessageFrame(frameId ^ 1, new byte[] { 0x5a });
            StartFxosc(bus);
            foreach(var number in new[] { 0, 3 })
            {
                var instance = Instances[number];
                var can = (YuntuFlexCAN)machine[$"sysbus.can{number}"];
                var address = instance.BaseAddress;
                var globalMask = address + 0x10;
                var flags = address + InterruptFlag1;
                var mailbox = address + Mailbox0;
                var control2 = address + 0x34;
                var memoryControl = address + 0xae0;
                var injectionAddress = address + 0xae4;
                var dataPattern = address + 0xae8;
                var report = address + 0xaf0;
                var rawData = address + 0xaf4;
                var status = address + 0xafc;
                var physicalHits = physicalMasks + instance.Mailboxes * sizeof(uint);
                var physicalGlobal = physicalHits + 0x20;
                bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
                bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
                var frozen = bus.ReadDoubleWord(address);
                bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | writeConfig);
                bus.WriteDoubleWord(memoryControl, 0);
                bus.WriteDoubleWord(globalMask, fullMask);
                bus.WriteDoubleWord(injectionAddress, physicalGlobal);
                bus.WriteDoubleWord(dataPattern, 1u << 18);
                bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                Equal(fullMask >> 16 & 0xff, bus.ReadByte(globalMask + 2), "the regular global mask register corrects its addressed byte");
                Equal(host | physicalGlobal, bus.ReadDoubleWord(report), "regular global mask reports its physical RAM word");
                bus.WriteDoubleWord(status, correctable);
                Equal(fullMask, bus.ReadDoubleWord(address + 0xaa0), "the RAM alias corrects the same global mask word");
                Equal(fullMask ^ (1u << 18), bus.ReadDoubleWord(rawData), "the alias reports the raw flipped mask bit");

                foreach(var (maskAddress, mode) in new[] { (physicalGlobal, 0u), (physicalMasks, individualMasks) })
                {
                    bus.WriteDoubleWord(address, frozen | mode);
                    bus.WriteDoubleWord(address + ReceiveIndividualMask, fullMask);
                    bus.WriteDoubleWord(mailbox + 4, frameId << 18);
                    bus.WriteDoubleWord(mailbox, rxEmpty);
                    bus.WriteDoubleWord(flags, 1);
                    bus.WriteDoubleWord(status, correctable | internalError);
                    bus.WriteDoubleWord(injectionAddress, maskAddress);
                    bus.WriteDoubleWord(dataPattern, 1u << 18);
                    bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                    bus.WriteDoubleWord(address, (frozen | mode) & ~halt);
                    can.OnFrameReceived(otherIdentifier);
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "a corrected mask still rejects another identifier");
                    Equal(matching | maskAddress, bus.ReadDoubleWord(report), "the matcher reports the actual mask it read");
                    Equal(correctable, bus.ReadDoubleWord(status), "a corrected mask sets the ECC status");
                    bus.WriteDoubleWord(status, correctable);
                    var normal = (frozen | mode) & ~(halt | freezeEnable);
                    bus.WriteDoubleWord(address, normal);
                    Equal(0, bus.ReadDoubleWord(address) & freezeStatus, "FRZ and HALT are clear before the uncorrectable read");
                    bus.WriteDoubleWord(dataPattern, 3u << 18);
                    bus.WriteDoubleWord(memoryControl, internalInjection | internalError | freezeOnError);
                    can.OnFrameReceived(otherIdentifier);
                    Equal(freezeStatus, bus.ReadDoubleWord(address) & freezeStatus, "an uncorrectable mask sets FRZ and HALT and freezes reception");
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "the faulted match does not complete the mailbox");
                    Equal(internalError, bus.ReadDoubleWord(status), "the matcher sets the internal error status");

                    bus.WriteDoubleWord(status, internalError);
                    bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
                    bus.WriteDoubleWord(address, normal);
                    can.OnFrameReceived(otherIdentifier);
                    Equal(0, bus.ReadDoubleWord(address) & freezeStatus, "without NCEFAFRZ, an uncorrectable read leaves FRZ and HALT clear");
                    Equal(1, bus.ReadDoubleWord(flags) & 1, "with Freeze disabled the corrupted mask changes acceptance");
                    Equal((frameId ^ 1) << 18, bus.ReadDoubleWord(mailbox + 4), "the accepted identifier still comes from the wire");
                }

                bus.WriteDoubleWord(address, frozen | fifoEnable);
                bus.WriteDoubleWord(flags, uint.MaxValue);
                bus.WriteDoubleWord(status, internalError);
                bus.WriteDoubleWord(address + 0x48, uint.MaxValue);
                bus.WriteDoubleWord(address + LegacyFilter0, frameId << 19);
                bus.WriteDoubleWord(address + LegacyFilter0 + 4, (frameId + 1) << 19);
                bus.WriteDoubleWord(injectionAddress, physicalGlobal + 4);
                bus.WriteDoubleWord(dataPattern, 1);
                bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                bus.WriteDoubleWord(address, (frozen | fifoEnable) & ~halt);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0xa5 }));
                Equal(matching | (physicalGlobal + 4), bus.ReadDoubleWord(report), "legacy filtering reads RXFGMASK through the ECC path");
                Equal(correctable, bus.ReadDoubleWord(status), "legacy mask correction is reported");
                bus.WriteDoubleWord(status, correctable);
                bus.WriteDoubleWord(memoryControl, 0);
                can.OnFrameReceived(new CANMessageFrame(frameId + 1, new byte[] { 0x5a }));
                bus.WriteDoubleWord(injectionAddress, physicalHits + 4);
                bus.WriteDoubleWord(dataPattern, 3);
                bus.WriteDoubleWord(memoryControl, hostInjection | hostError);
                Equal(0, bus.ReadDoubleWord(address + 0x4c), "RXFIR initially reads the unaffected first result");
                bus.WriteDoubleWord(flags, fifoAvailable);
                ExpectMailboxBusFault(() => bus.ReadDoubleWord(address + 0x4c));
                Equal(uncorrectable | host | (physicalHits + 4), bus.ReadDoubleWord(report), "RXFIR targets the physical result at the current head");
                Equal(hostError, bus.ReadDoubleWord(status), "a FIFO result fault sets the host error flag");
                bus.WriteDoubleWord(memoryControl, 0);
                Equal(1, bus.ReadDoubleWord(address + 0x4c), "disabling injection recovers the second filter result");
                bus.WriteDoubleWord(flags, fifoAvailable);

                bus.WriteDoubleWord(address, frozen | fifoEnable | individualMasks);
                bus.WriteDoubleWord(address + ReceiveIndividualMask, uint.MaxValue);
                bus.WriteDoubleWord(address + ReceiveIndividualMask + 4, uint.MaxValue);
                bus.WriteDoubleWord(status, hostError);
                bus.WriteDoubleWord(injectionAddress, physicalMasks + 4);
                bus.WriteDoubleWord(dataPattern, 1);
                bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                bus.WriteDoubleWord(address, (frozen | fifoEnable | individualMasks) & ~halt);
                can.OnFrameReceived(new CANMessageFrame(frameId + 1, new byte[] { 0x5a }));
                Equal(1, bus.ReadDoubleWord(address + 0x4c), "legacy FIFO keeps the match after correcting the individual mask");
                Equal(matching | (physicalMasks + 4), bus.ReadDoubleWord(report), "legacy FIFO reports its selected individual mask word");
                Equal(correctable, bus.ReadDoubleWord(status), "legacy FIFO's individual mask correction is reported");
                can.Reset();
            }
            Console.WriteLine("IPK FlexCAN receive mask ECC checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANEnhancedFIFOECC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            const uint halt = 1u << 28, freezeAck = 1u << 24, writeRAM = 1u << 28, configWrites = 1u << 29;
            const uint hostInjection = 1u << 15, internalInjection = 1u << 14, freezeOnError = 1u << 7;
            const uint correctable = 1u << 16, internalError = 1u << 18, hostError = 1u << 19;
            const uint host = 4u << 16, receiveMatching = 3u << 16, nonCorrectable = 1u << 24;
            const uint available = 1u << 28, filterRAM = 0xd50, fifoRAM = 0x710, frameId = 0x048e3456;
            var frame = new CANMessageFrame(frameId, new byte[] { 0xa5 }, extendedFormat: true);
            StartFxosc(bus);

            for(var number = 0; number < 3; number++)
            {
                var instance = Instances[number];
                var can = (YuntuFlexCAN)machine[$"sysbus.can{number}"];
                var address = instance.BaseAddress;
                var control2 = address + 0x34;
                var memoryControl = address + 0xae0;
                var injectionAddress = address + 0xae4;
                var dataPattern = address + 0xae8;
                var report = address + 0xaf0;
                var rawData = address + 0xaf4;
                var syndrome = address + 0xaf8;
                var status = address + 0xafc;
                var fifoControl = address + 0xc0c;
                var fifoStatus = address + 0xc14;
                var output = address + 0x2000;
                var filter = address + 0x3000;

                bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
                bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
                var frozen = bus.ReadDoubleWord(address);
                var control = bus.ReadDoubleWord(control2) | configWrites;
                bus.WriteDoubleWord(control2, control | writeRAM);
                bus.WriteDoubleWord(memoryControl, 0); // Unlock MECR.
                bus.WriteDoubleWord(fifoControl, (1u << 31) | (1u << 16)); // One extended filter, masked exact match.
                bus.WriteDoubleWord(filter, frameId);
                bus.WriteDoubleWord(filter + 4, 0x3fffffff);
                bus.WriteDoubleWord(output + 0x88, 0x12345678);
                bus.WriteDoubleWord(injectionAddress, fifoRAM + 0x50 + 8);
                bus.WriteDoubleWord(dataPattern, 1);
                bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                Equal(0x12345678, bus.ReadDoubleWord(output + 0x88), "Freeze corrects the second raw FIFO slot");
                Equal(host | (fifoRAM + 0x50 + 8), bus.ReadDoubleWord(report), "FIFO report uses packed RAM addresses");
                Equal(0x12345679, bus.ReadDoubleWord(rawData), "raw FIFO data includes the injected bit");
                bus.WriteDoubleWord(status, correctable);

                bus.WriteDoubleWord(injectionAddress, filterRAM);
                Equal(frameId & 0xff, bus.ReadByte(filter), "CPU filter reads correct the accessed byte");
                Equal(host | filterRAM, bus.ReadDoubleWord(report), "a CPU filter error reports the filter RAM address");
                Equal(0x9c, bus.ReadDoubleWord(syndrome), "the filter byte's syndrome names only the selected lane");
                bus.WriteDoubleWord(status, correctable);
                bus.WriteDoubleWord(control2, control);

                bus.WriteDoubleWord(memoryControl, internalInjection | correctable);
                bus.WriteDoubleWord(address, frozen & ~halt);
                can.OnFrameReceived(frame);
                Equal(1, bus.ReadDoubleWord(fifoStatus) & 63, "filter correction preserves the match");
                Equal(receiveMatching | filterRAM, bus.ReadDoubleWord(report), "internal filter ECC reports receive matching");
                Equal(correctable, bus.ReadDoubleWord(status), "internal filter reads latch a correctable error");
                bus.WriteDoubleWord(status, correctable);
                bus.WriteDoubleWord(injectionAddress, filterRAM + 4);
                bus.WriteDoubleWord(dataPattern, 3);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError | freezeOnError);
                can.OnFrameReceived(frame);
                Equal(1, bus.ReadDoubleWord(fifoStatus) & 63, "a fault in the upper filter word does not enqueue a frame");
                Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "an uncorrectable filter read puts FlexCAN in Freeze");
                Equal(nonCorrectable | receiveMatching | (filterRAM + 4), bus.ReadDoubleWord(report), "receive matching reports the failing half of the filter");
                Equal(internalError, bus.ReadDoubleWord(status), "the filter fault latches the internal flag");

                bus.WriteDoubleWord(status, internalError);
                bus.WriteDoubleWord(memoryControl, hostInjection | hostError);
                bus.WriteDoubleWord(injectionAddress, fifoRAM + 0x50 + 8);
                bus.WriteDoubleWord(address, frozen & ~halt);
                can.OnFrameReceived(frame);
                Equal(0xa5000000, bus.ReadDoubleWord(output + 8), "the first FIFO slot is outside the injection address");
                Equal(0, bus.ReadDoubleWord(status), "another FIFO slot does not report an error");
                bus.WriteDoubleWord(fifoStatus, available);
                ExpectMailboxBusFault(() => bus.ReadDoubleWord(output + 8));
                Equal(nonCorrectable | host | (fifoRAM + 0x50 + 8), bus.ReadDoubleWord(report), "the output follows the physical slot at the head");
                Equal(hostError, bus.ReadDoubleWord(status), "reading the bad FIFO slot latches a host error");
                Equal(1, bus.ReadDoubleWord(fifoStatus) & 63, "an ECC fault preserves the frame in the FIFO");
                bus.WriteDoubleWord(memoryControl, 0);
                Equal(0xa5000000, bus.ReadDoubleWord(output + 8), "disabling injection recovers the stored frame");
                bus.WriteDoubleWord(fifoStatus, available);

                bus.WriteDoubleWord(status, hostError);
                CheckClearDuringDMA(refill: false);
                CheckClearDuringDMA(refill: true);
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(fifoControl, 1u << 31); // Two standard filters.
                bus.WriteDoubleWord(filter, uint.MaxValue);
                bus.WriteDoubleWord(filter + 4, (0x123u << 16) | 0xfff);
                bus.WriteDoubleWord(injectionAddress, filterRAM + 4);
                bus.WriteDoubleWord(dataPattern, 3u << 16);
                bus.WriteDoubleWord(memoryControl, internalInjection | internalError);
                bus.WriteDoubleWord(address, frozen & ~halt);
                can.OnFrameReceived(new CANMessageFrame(0x120, new byte[] { 0x5a }));
                Equal(1, bus.ReadDoubleWord(fifoStatus) & 63, "without Freeze the corrupted second filter can match");
                Equal(0x120u << 18, bus.ReadDoubleWord(output + 4), "ECC does not alter the received identifier");
                Equal(1, bus.ReadDoubleWord(output + 12), "the higher standard word retains its filter index");
                Equal(nonCorrectable | receiveMatching | (filterRAM + 4), bus.ReadDoubleWord(report), "the second standard filter reports its own RAM word");
                can.Reset();

                void CheckClearDuringDMA(bool refill)
                {
                    const uint dmaEnable = 1u << 15, clear = 1u << 27, empty = 1u << 17, watermark = 1u << 29;
                    const ulong dma = 0x40008000, descriptor = dma + 0x400;
                    const uint destination = 0x20001600;
                    var replacement = new CANMessageFrame(frameId, new byte[] { 0x5a }, extendedFormat: true);
                    var corrections = 0u;
                    bus.WriteDoubleWord(address, frozen);
                    bus.WriteDoubleWord(fifoStatus, clear | available | watermark);
                    bus.WriteDoubleWord(fifoControl, (1u << 31) | (2u << 26) | (1u << 16)); // Payload word ends DMA.
                    bus.WriteDoubleWord(injectionAddress, fifoRAM + 8);
                    bus.WriteDoubleWord(dataPattern, 1);
                    bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                    bus.WriteDoubleWord(address, frozen | dmaEnable);
                    bus.WriteDoubleWord(address, (frozen | dmaEnable) & ~halt);

                    bus.WriteDoubleWord(IPCBase + 8 * sizeof(uint), ClockEnable);
                    bus.WriteByte(dma + 0x40, instance.DMARequest);
                    bus.WriteDoubleWord(dma + 0x24, 1);
                    bus.WriteDoubleWord(descriptor, (uint)(output + 8));
                    bus.WriteDoubleWord(descriptor + 4, 0x02020000);
                    bus.WriteDoubleWord(descriptor + 8, 4);
                    bus.WriteDoubleWord(descriptor + 0x10, destination);
                    bus.WriteDoubleWord(descriptor + 0x14, 0x00010000);
                    bus.WriteDoubleWord(descriptor + 0x1c, 0x00010008); // One transfer, disable the request on completion.
                    bus.WriteDoubleWord(destination, 0);
                    can.OnFrameReceived(frame);
                    can.CorrectableMemoryError.AddStateChangedHook(ClearOnCorrection);
                    try
                    {
                        bus.WriteDoubleWord(dma + 0x18, 1);
                    }
                    finally
                    {
                        can.CorrectableMemoryError.RemoveStateChangedHook(ClearOnCorrection);
                    }
                    Equal(1, corrections, "DMA reads the corrected payload once");
                    Equal(0xa5000000, bus.ReadDoubleWord(destination), "DMA retains the corrected word across ERFCLR");
                    bus.WriteDoubleWord(memoryControl, 0);
                    bus.WriteDoubleWord(status, correctable);
                    if(!refill)
                    {
                        Equal(empty, bus.ReadDoubleWord(fifoStatus), "the old DMA read cannot pop the cleared FIFO");
                        can.OnFrameReceived(replacement);
                    }
                    Equal(available | watermark | 1, bus.ReadDoubleWord(fifoStatus), "the replacement owns the first FIFO slot");
                    bus.WriteDoubleWord(dma + 0x18, 1);
                    Equal(0x5a000000, bus.ReadDoubleWord(destination), "the next DMA request reads the replacement");
                    Equal(empty, bus.ReadDoubleWord(fifoStatus), "only the new transfer advances the replacement");

                    void ClearOnCorrection(bool high)
                    {
                        if(!high) return;
                        corrections++;
                        bus.WriteDoubleWord(address, frozen | dmaEnable);
                        bus.WriteDoubleWord(fifoStatus, clear | available | watermark);
                        bus.WriteDoubleWord(address, (frozen | dmaEnable) & ~halt);
                        if(refill) can.OnFrameReceived(replacement);
                    }
                }
            }
            Console.WriteLine("IPK FlexCAN enhanced FIFO ECC checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckMailboxGuestBusFault(IMachine machine, ulong mailbox)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000400, handler = 0x20000500;
            const uint stack = 0x20002000, result = 0x20000600;
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            bus.WriteDoubleWord(vectors + 5 * 4, handler | 1);
            cpu.AssembleBlock(code, $@"
ldr r0, =0xe000ed24
ldr r1, [r0]
orr r1, r1, #(1 << 17)
str r1, [r0]
ldr r0, ={mailbox}
ldr r1, [r0]
b .
");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={result}
ldr r1, =0xe000ed28
ldr r2, [r1]
str r2, [r0]
ldr r1, =0xe000ed38
ldr r2, [r1]
str r2, [r0, #4]
b .
");
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(50u));
            cpu.IsHalted = true;
            Equal(0x8200, bus.ReadDoubleWord(result) & 0xff00, "Cortex-M records a precise BusFault");
            Equal((uint)mailbox, bus.ReadDoubleWord(result + 4), "BFAR contains the mailbox address");
        }

        private static void ExpectMailboxBusFault(Action read)
        {
            try
            {
                read();
            }
            catch(BusAccessException)
            {
                return;
            }
            throw new InvalidOperationException("An uncorrectable mailbox read must fail its bus transaction");
        }

        public static void CheckYuntuFlexCANIPCReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            StartFxosc(bus);
            for(var number = 0; number < Instances.Length; number++)
            {
                var instance = Instances[number];
                var can = (YuntuFlexCAN)machine[$"sysbus.can{number}"];
                var mcr = instance.BaseAddress + ModuleConfiguration;
                var control = instance.BaseAddress + 4;
                var esr = instance.BaseAddress + 0x20;
                var mailbox = instance.BaseAddress + Mailbox0;
                var flags = instance.BaseAddress + InterruptFlag1;
                var mask = instance.BaseAddress + InterruptMask1;
                var clock = IPCBase + 4 * instance.ClockIndex;
                const uint softwareReset = 1u << 1, selfWake = 1u << 22, wakeMask = 1u << 26;
                const uint halt = 1u << 28, doze = 1u << 18, wakeFlag = 1;
                const uint timing = 0x01320004, frameId = 0x123, rxEmpty = 4u << 24;
                var prefix = $"CAN{number} IPC reset";

                bus.WriteDoubleWord(clock, ClockEnable);
                bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
                bus.WriteDoubleWord(control, timing);
                bus.WriteDoubleWord(mailbox + 4, frameId << 18);
                bus.WriteDoubleWord(mailbox, rxEmpty);
                bus.WriteDoubleWord(mask, 1);
                var normal = (bus.ReadDoubleWord(mcr) & ~halt) | selfWake | wakeMask;
                bus.WriteDoubleWord(mcr, normal);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0xa5 }));
                Equal(1, bus.ReadDoubleWord(flags) & 1, $"{prefix}: frame sets mailbox status");
                Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, $"{prefix}: mailbox IRQ is active");
                bus.WriteDoubleWord(mcr, normal | doze);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0x5a }));
                Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, $"{prefix}: wake event is latched");
                Equal(1, can.WakeUp.IsSet ? 1u : 0u, $"{prefix}: wake IRQ is active");

                bus.WriteDoubleWord(clock, 0);
                Equal(timing, bus.ReadDoubleWord(control), $"{prefix}: gating alone preserves bit timing");
                Equal(1, bus.ReadDoubleWord(flags) & 1, $"{prefix}: gating alone preserves mailbox status");
                bus.WriteDoubleWord(clock, ClockEnable | softwareReset);
                Equal(0, bus.ReadDoubleWord(control), $"{prefix}: SWREN resets bit timing");
                Equal(0, bus.ReadDoubleWord(mcr) & (selfWake | wakeMask), $"{prefix}: SWREN clears wake enable and mask");
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"{prefix}: SWREN clears the wake event");
                Equal(0, bus.ReadDoubleWord(flags), $"{prefix}: SWREN clears mailbox flags");
                Equal(0, bus.ReadDoubleWord(mask), $"{prefix}: SWREN clears mailbox masks");
                Equal(0, can.WakeUp.IsSet ? 1u : 0u, $"{prefix}: SWREN lowers wake IRQ");
                Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, $"{prefix}: SWREN lowers mailbox IRQ");

                var identifier = bus.ReadDoubleWord(mailbox + 4);
                bus.WriteDoubleWord(control, timing);
                bus.WriteDoubleWord(mcr, normal | doze);
                bus.WriteByte(mailbox + 4, (byte)(identifier ^ 0xffu));
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0 }));
                Equal(0, bus.ReadDoubleWord(control), $"{prefix}: held SWREN rejects word writes");
                Equal(identifier, bus.ReadDoubleWord(mailbox + 4), $"{prefix}: held SWREN rejects byte writes");
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"{prefix}: held SWREN rejects external wake");

                bus.WriteDoubleWord(clock, ClockEnable);
                bus.WriteDoubleWord(control, timing);
                bus.WriteDoubleWord(mailbox + 4, frameId << 18);
                bus.WriteDoubleWord(mailbox, rxEmpty);
                bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) & ~halt);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0x7c }));
                Equal(1, bus.ReadDoubleWord(flags) & 1, $"{prefix}: first frame after reconfiguration is received");
                Equal(0x7c000000, bus.ReadDoubleWord(mailbox + 8), $"{prefix}: RX data after reconfiguration");

                foreach(var readByte in new[] { false, true })
                {
                    var access = readByte ? "byte" : "word";
                    var payload = readByte ? (byte)0x63 : (byte)0x96;
                    bus.WriteDoubleWord(mailbox, rxEmpty);
                    bus.WriteDoubleWord(clock, ClockEnable | softwareReset);
                    if(readByte)
                    {
                        bus.ReadByte(mailbox + 3);
                    }
                    else
                    {
                        bus.ReadDoubleWord(mailbox);
                    }

                    bus.WriteDoubleWord(clock, ClockEnable);
                    bus.WriteDoubleWord(control, timing);
                    bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) & ~halt);
                    Equal(0, bus.ReadDoubleWord(flags) & 1, $"{prefix}: mailbox flag is clear before the new frame");
                    can.OnFrameReceived(new CANMessageFrame(frameId, new[] { payload }));
                    Equal(1, bus.ReadDoubleWord(flags) & 1, $"{prefix}: C/S {access} read during SWREN does not lock the mailbox");
                    Equal((uint)payload << 24, bus.ReadDoubleWord(mailbox + 8), $"{prefix}: first frame updates RX data after a held-reset {access} read");
                }
            }
            CheckTransmitAfterReset(machine, bus, resetOnBitError: false);
            CheckTransmitAfterReset(machine, bus, resetOnBitError: true);
            Console.WriteLine("IPK FlexCAN IPC reset checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckTransmitAfterReset(IMachine machine, IBusController bus, bool resetOnBitError)
        {
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var cpu = (CortexM)machine["sysbus.cpu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var status = address + 0x20;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, disable = 1u << 31, peripheralClock = 1u << 13;
            const uint noSelfReception = 1u << 17, transmitting = 1u << 6, ackError = 1u << 13;
            const uint nominalTiming = 0x05320004; // 500 kbit/s with a 48 MHz Fast Bus.
            const uint errorMask = 1u << 14;
            const ulong crcDelimiterEnd = 92_000, ackSlotEnd = 94_000, oldErrorTail = 34_000, integration = 22_000, completion = 110_000;
            var resetFromIRQ = false;
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            try
            {
                can.Reset();
                Configure(acknowledge: resetOnBitError);
                if(resetOnBitError)
                {
                    can.BusError.AddStateChangedHook(ResetOnError);
                    can.SetTransmitBitError(true);
                }
                Arm(0xa5);
                if(resetOnBitError)
                {
                    RunFor(crcDelimiterEnd);
                    Equal(1, resetFromIRQ ? 1u : 0u, "The CRC delimiter error resets the controller at the IRQ edge");
                    can.SetTransmitBitError(false);
                }
                else
                {
                    RunFor(ackSlotEnd + 1);
                    Equal(ackError, bus.ReadDoubleWord(status) & ackError, "The first attempt failed and is still signaling its error");
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "The failed transmission has not completed");
                    machine.Reset();
                    cpu.IsHalted = true;
                }
                Configure(acknowledge: true);
                Arm(0x5a);
                RunFor(2_000);
                Equal(transmitting, bus.ReadDoubleWord(status) & transmitting, "Reset releases the cancelled local error tail before the next SOF");
                if(resetOnBitError)
                {
                    // A stale release would arbitrate the queued peer in the middle of the new TX.
                    can.QueueReplayFrame("456#C3");
                }

                var previousDeadline = oldErrorTail - integration;
                RunFor(previousDeadline - 2_000);
                Equal(transmitting, bus.ReadDoubleWord(status) & transmitting, "The former error deadline cannot end the new transmission");
                Equal(0, (uint)sent.Count, "No pre-reset frame reaches the wire output");
                RunFor(completion - previousDeadline - 1);
                Equal(0, bus.ReadDoubleWord(flags) & 1, "The new frame is still pending one nanosecond before EOF");
                RunFor(1);
                Equal(1, bus.ReadDoubleWord(flags) & 1, "Only the new frame sets its completion flag");
                Equal(1, (uint)sent.Count, "Only the new frame reaches the wire output");
                Equal(0x5a, sent[0].Data[0], "The transmitted payload belongs to the new mailbox");
                if(!resetOnBitError)
                {
                    CheckResetOnFrameSent();
                }
            }
            finally
            {
                can.FrameSent -= sent.Add;
                if(resetOnBitError)
                {
                    can.BusError.RemoveStateChangedHook(ResetOnError);
                    can.SetTransmitBitError(false);
                }
            }

            void ResetOnError(bool high)
            {
                if(!high || resetFromIRQ) return;
                resetFromIRQ = true;
                can.Reset();
            }

            void CheckResetOnFrameSent()
            {
                const uint softwareReset = 1u << 1, classicCRC = 0x040c; // 123#A5
                var clock = IPCBase + 4 * instance.ClockIndex;
                var mask = address + InterruptMask1;
                RunFor(6_000); // Three recessive intermission bits at 500 kbit/s.
                bus.WriteDoubleWord(flags, 1);
                bus.WriteDoubleWord(mask, 1);
                can.FrameSent += ResetAtEOF;
                try
                {
                    Arm(0xa5);
                    RunFor(completion);
                }
                finally
                {
                    can.FrameSent -= ResetAtEOF;
                }
                Equal(2, (uint)sent.Count, "The acknowledged frame reaches the peer once before reset");
                Equal(0xa5, sent[1].Data[0], "The peer receives the payload that triggered reset");
                Equal(0, bus.ReadDoubleWord(address + 4), "SWREN at EOF clears CTRL1");
                Equal(0, bus.ReadDoubleWord(mask), "SWREN at EOF clears IMASK1");
                Equal(0, bus.ReadDoubleWord(flags), "The old completion cannot republish IFLAG1 after SWREN");
                Equal(0, bus.ReadDoubleWord(address + 0x38), "The old completion cannot republish ESR2 after SWREN");
                Equal(0, bus.ReadDoubleWord(address + 0x44), "The old completion cannot republish CRCR after SWREN");
                Equal(0, bus.ReadDoubleWord(address + 0xc08), "The old completion cannot republish FDCRC after SWREN");
                Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "The mailbox IRQ stays low after SWREN at EOF");
                Equal(0x08010000, bus.ReadDoubleWord(mailbox) & 0xffff0000, "The acknowledged mailbox stays inactive with DLC 1");
                Equal(0x123u << 18, bus.ReadDoubleWord(mailbox + 4), "SWREN preserves the transmitted identifier");
                Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "SWREN preserves the transmitted data");

                Configure(acknowledge: true);
                bus.WriteDoubleWord(mask, 1);
                Arm(0xa5);
                RunFor(completion);
                Equal(3, (uint)sent.Count, "A fresh transmission reaches the peer once after SWREN");
                Equal(1, bus.ReadDoubleWord(flags), "The new transmission publishes IFLAG1");
                Equal(classicCRC, bus.ReadDoubleWord(address + 0x44), "The new transmission publishes its CRC");
                Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "The new transmission asserts its mailbox IRQ");

                void ResetAtEOF(CANMessageFrame _)
                {
                    bus.WriteDoubleWord(clock, ClockEnable | softwareReset);
                    bus.WriteDoubleWord(clock, ClockEnable);
                }
            }

            void Configure(bool acknowledge)
            {
                Equal(48_000_000, (uint)scu.FastBusFrequency, "Fast Bus is available for immediate CAN reconfiguration");
                can.SetHostAck(acknowledge);
                bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
                var padFunction = (uint)instance.RxMuxFunction << 8;
                bus.WriteDoubleWord(instance.RxMuxRegister, padFunction);
                bus.WriteDoubleWord(instance.RxMuxRegister + 4, padFunction);
                var frozen = bus.ReadDoubleWord(address) | noSelfReception;
                bus.WriteDoubleWord(address, frozen | disable);
                bus.WriteDoubleWord(address + 4, peripheralClock);
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, nominalTiming | peripheralClock | errorMask);
                bus.WriteDoubleWord(address, frozen & ~halt);
                RunFor(integration);
            }

            void Arm(byte payload)
            {
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, (uint)payload << 24);
                bus.WriteDoubleWord(mailbox, 0x0c010000);
            }
        }

        public static void CheckYuntuFlexCANReceiveMailboxBusyReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mcr = address + ModuleConfiguration;
            var flags = address + InterruptFlag2;
            const uint index = 34, mailboxFlag = 1u << (int)(index - 32), frameId = 0x456;
            var mailbox = address + Mailbox0 + index * MailboxStride;
            const uint ipcReset = 1u << 1, softReset = 1u << 25, freezeAck = 1u << 24, halt = 1u << 28;
            const uint busy = 1u << 24, empty = 4u << 24, originalPayload = 0xdecafbad;
            const ulong moveIn = 110_000, resetLead = 70;

            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            StartFxosc(bus);
            Equal(48_000_000, (uint)scu.FastBusFrequency, "The modeled host cycle lasts just under 21 ns");
            ConfigureReceiver();

            foreach(var software in new[] { false, true })
            {
                var resetName = software ? "MCR.SOFTRST" : "IPC.SWREN";
                can.QueueReplayFrame("456#A5");
                if(software)
                {
                    // At 16 MHz PE and 48 MHz CHI, a request 70 ns early starts
                    // the second reset phase before move-in and acknowledges during BUSY.
                    RunFor(moveIn - resetLead);
                    bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) | softReset);
                    RunFor(resetLead);
                    Equal(softReset, bus.ReadDoubleWord(mcr) & (softReset | freezeAck), "SOFTRST is pending when copy starts");
                }
                else
                {
                    RunFor(moveIn);
                }
                Equal(busy, bus.ReadDoubleWord(mailbox) & busy, $"{resetName}: MB34 is BUSY before reset takes effect");
                Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, $"{resetName}: MB34 has yet to publish IFLAG2");

                if(software)
                {
                    RunFor(20);
                    Equal(freezeAck, bus.ReadDoubleWord(mcr) & (softReset | freezeAck), "SOFTRST takes effect before the 21 ns copy deadline");
                }
                else
                {
                    bus.WriteDoubleWord(clock, ClockEnable | ipcReset);
                    Equal(ClockEnable | ipcReset, bus.ReadDoubleWord(clock), "IPC holds CAN0 in reset");
                    Equal(0, bus.ReadDoubleWord(address + 4), "IPC reset has already cleared CTRL1");
                    RunFor(1_000);
                    bus.WriteDoubleWord(clock, ClockEnable);
                }
                RunFor(1_000);
                Equal(0, bus.ReadDoubleWord(mailbox) & busy, $"{resetName}: no stale BUSY remains");
                Equal(originalPayload, bus.ReadDoubleWord(mailbox + 8), $"{resetName}: the cancelled frame does not change mailbox RAM");
                Equal(0, bus.ReadDoubleWord(flags) & mailboxFlag, $"{resetName}: the cancelled frame never publishes IFLAG2");
                Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, $"{resetName}: the cancelled frame leaves the IRQ low");

                ConfigureReceiver();
                can.QueueReplayFrame("456#5A");
                RunFor(150_000);
                Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, $"{resetName}: reconfigured MB34 receives the next frame");
                Equal(0x5au, bus.ReadDoubleWord(mailbox + 8) >> 24, $"{resetName}: the next frame publishes fresh payload");
                bus.WriteDoubleWord(flags, mailboxFlag);
                bus.WriteDoubleWord(mailbox + 8, originalPayload);
                bus.WriteDoubleWord(mailbox, empty);
            }
            Console.WriteLine("IPK FlexCAN receive mailbox BUSY reset checked");
            Environment.ExitCode = 0;

            void ConfigureReceiver()
            {
                var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | halt | 0x3f;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 0x01720004); // 500 kbit/s at 16 MHz.
                bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(address + InterruptMask2, mailboxFlag);
                bus.WriteDoubleWord(mailbox + 4, frameId << 18);
                bus.WriteDoubleWord(mailbox + 8, originalPayload);
                bus.WriteDoubleWord(mailbox, empty);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
            }
        }

        public static void CheckYuntuFlexCANInstances(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var nvic = (IGPIOReceiver)machine["sysbus.nvic"];
            var bus = machine.SystemBus;
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 8 * sizeof(uint), ClockEnable); // DMA.
            for(var number = 0; number < Instances.Length; number++)
            {
                var instance = Instances[number];
                var name = $"CAN{number}";
                var can = (YuntuFlexCAN)machine[$"sysbus.can{number}"];
                var address = instance.BaseAddress;
                var hasUpperMailboxes = instance.Mailboxes == 64;
                bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);

                CheckIRQRoute(can.ErrorWarning, nvic, instance.WarningIRQ, $"{name} warning");
                CheckIRQRoute(can.BusError, nvic, instance.WarningIRQ + 1, $"{name} bus error");
                CheckIRQRoute(can.WakeUp, nvic, instance.WarningIRQ + 2, $"{name} wake-up");

                var lowerMask = bus.ReadDoubleWord(address + InterruptMask1);
                Equal(0, lowerMask, $"{name} reset IMASK1");
                Equal(0, bus.ReadDoubleWord(address + InterruptMask2), $"{name} reset IMASK2");
                var lastMask = ReceiveIndividualMask + (instance.Mailboxes - 1) * 4;
                bus.WriteDoubleWord(address + lastMask, MaskPattern);
                Equal(MaskPattern, bus.ReadDoubleWord(address + lastMask), $"{name} last RXIMR");
                Equal(0, can.RegistersCollection.TryRead((long)(lastMask + 4), out _) ? 1u : 0u, $"{name} RXIMR beyond capacity");
                Equal(hasUpperMailboxes ? 1u : 0u, can.RegistersCollection.TryRead(EnhancedFifoControl, out _) ? 1u : 0u,
                    $"{name} enhanced FIFO register availability");

                bus.WriteDoubleWord(address + ModuleConfiguration,
                    (bus.ReadDoubleWord(address + ModuleConfiguration) & ~0x7fu) | AbortEnable | (instance.Mailboxes - 1));
                Equal(AbortEnable, bus.ReadDoubleWord(address + ModuleConfiguration) & AbortEnable, $"{name} abort enable");
                CheckMailboxIRQ(bus, address, 0, instance.WarningIRQ + 3, $"{name} MB0");
                CheckMailboxIRQ(bus, address, 31, instance.WarningIRQ + 4, $"{name} MB31");
                if(hasUpperMailboxes)
                {
                    CheckMailboxIRQ(bus, address, 32, instance.WarningIRQ + 5, $"{name} MB32");
                    CheckMailboxIRQ(bus, address, 63, instance.WarningIRQ + 6, $"{name} MB63");
                }
                else
                {
                    Equal(0, (uint)can.Mailbox32To47.Endpoints.Count, $"{name} has no MB32–47 IRQ");
                    Equal(0, (uint)can.Mailbox48To63.Endpoints.Count, $"{name} has no MB48–63 IRQ");
                    bus.WriteDoubleWord(address + InterruptMask2, uint.MaxValue);
                    bus.WriteDoubleWord(address + Mailbox0 + 32 * MailboxStride, AbortCode);
                    Equal(0, bus.ReadDoubleWord(address + InterruptMask2), $"{name} IMASK2 is reserved");
                    Equal(0, bus.ReadDoubleWord(address + InterruptFlag2), $"{name} MB32 abort ignored");
                }
                can.Reset();
                Equal(0, bus.ReadDoubleWord(address + InterruptMask1), $"{name} reset clears IMASK1");
                Equal(0, bus.ReadDoubleWord(address + ModuleConfiguration) & AbortEnable, $"{name} reset clears AEN");
                CheckFreezeOnlyFields(can, bus, address, name);
                CheckLegacyFifoDMA(can, bus, number);
                if(hasUpperMailboxes)
                {
                    CheckEnhancedFifoMemory(can, bus, address);
                    CheckEnhancedFifo(can, bus, number);
                }
                CheckControllerTimer(can, bus, number);
            }
            CheckClassicTransmission(machine, bus);
            CheckBusActivityStatus(machine, bus);
            CheckExternalTransmitClockGate(machine, bus);
            CheckTransmitWarning(machine, bus);
            CheckTransmitErrorCounterWrites(machine, bus);
            CheckReceiveErrorCounter(machine, bus);
            CheckErrorOverrun(machine, bus);
            CheckFreezeAfterCurrentFrame(machine, bus);
            CheckModuleDisableAfterCurrentFrame(machine, bus);
            CheckLocalTransmitArbitration(machine, bus);
            CheckTransmitPriorityStatus(machine, bus);
            CheckClassicFrameVariants(machine, bus);
            CheckClassicReplay(machine, bus);
            CheckClassicRawDLC(machine, bus);
            CheckExpandedBitTiming(machine, bus);
            CheckFDTransmission(machine, bus);
            CheckFDTransmitAbort(machine, bus);
            CheckFDTransmitPayloadPadding(machine, bus);
            CheckFDTransmitArbitrationDelay(machine, bus);
            CheckFDLoopback(machine, bus);
            CheckFDReplay(machine, bus);
            CheckReceiveMailboxLock(machine, bus);
            CheckLegacyFifoCPU(machine, bus);
            CheckLegacyFifoFilterMasks(machine, bus);
            CheckReplayTimestamps(machine, bus);
            CheckExternalTimerTimestamps(machine, bus);
            CheckTransmitCRC(machine, bus);
            CheckSelfWakeUp(machine, bus);
            CheckPhysicalSelfWakeUp(machine, bus);
            CheckPretendedNetworking(machine, bus);
            CheckRemoteRequestHandling(machine, bus);
            CheckMailboxRAMBanks(machine, bus);
            CheckLegacyFifoFDCompatibility(machine, bus);
            CheckFDTransceiverDelay(machine, bus);
            CheckListenOnlyReception(machine, bus);
            CheckLegacyMailboxMasks(machine, bus);
            Console.WriteLine("IPK FlexCAN instance checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANSelfWake(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            StartFxosc(bus);
            CheckSelfWakeUp(machine, bus);
            Console.WriteLine("IPK FlexCAN self-wake acknowledgement checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANDozeRequestDuringReception(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var esr = address + 0x20;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, lowPowerAck = 1u << 20, doze = 1u << 18, receiving = 1u << 3;
            const uint rxEmpty = 4u << 24;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            StartFxosc(bus);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            var normal = bus.ReadDoubleWord(mcr) & ~halt;
            bus.WriteDoubleWord(mcr, normal);
            WaitForBusIntegration();

            RequestDozeWhileReceiving("123#A5");
            bus.WriteDoubleWord(mcr, normal);
            Equal(0, bus.ReadDoubleWord(mcr) & (doze | lowPowerAck), "clearing DOZE cancels an unacknowledged request");
            RunFor(200_000);
            Equal(0, bus.ReadDoubleWord(mcr) & (doze | lowPowerAck), "the cancelled request stays clear after reception");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "the first frame completes after cancellation");
            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, rxEmpty);

            RequestDozeWhileReceiving("123#5A");
            RunFor(200_000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "the second frame reaches the mailbox before sleep");
            Equal(0x5a000000, bus.ReadDoubleWord(mailbox + 8), "the received data survives entry into Doze");
            Equal(doze | lowPowerAck, bus.ReadDoubleWord(mcr) & (doze | lowPowerAck), "LPMACK asserts only after the frame finishes");
            Console.WriteLine("IPK FlexCAN Doze request during reception checked");
            Environment.ExitCode = 0;

            void RequestDozeWhileReceiving(string frame)
            {
                can.QueueReplayFrame(frame);
                RunFor(20_000);
                Equal(receiving, bus.ReadDoubleWord(esr) & receiving, "a frame is in progress before requesting Doze");
                bus.WriteDoubleWord(mcr, normal | doze);
                Equal(doze, bus.ReadDoubleWord(mcr) & (doze | lowPowerAck), "DOZE is readable while LPMACK waits for the frame");
            }
        }

        public static void CheckYuntuFlexCANDeepSleep(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var rxPort = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var control = instance.BaseAddress + 4;
            var esr = instance.BaseAddress + 0x20;
            var flags = instance.BaseAddress + InterruptFlag1;
            var mailbox = instance.BaseAddress + Mailbox0;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var padFunction = (uint)instance.RxMuxFunction << 8;
            var wakeIRQ = instance.WarningIRQ + 2;
            var nvicOffset = 4ul * (ulong)(wakeIRQ / 32);
            var nvicMask = 1u << (wakeIRQ % 32);
            const uint halt = 1u << 28, notReady = 1u << 27, wakeMask = 1u << 26;
            const uint softReset = 1u << 25, freezeAck = 1u << 24;
            const uint selfWake = 1u << 22, lowPower = 1u << 20, doze = 1u << 18, wakeFlag = 1;
            const uint modeStatus = notReady | lowPower | doze;
            const uint nominalTiming = 0x01320004, frameId = 0x123, rxEmpty = 4u << 24;

            bus.WriteDoubleWord(0x4007e00c, 0); // PCU selects DeepSleep when SCR.SLEEPDEEP is set.
            StartFxosc(bus);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, padFunction);
            rxPort.OnGPIO(instance.RxPin, true);
            bus.WriteDoubleWord(control, nominalTiming);
            bus.WriteDoubleWord(mailbox + 4, frameId << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            var normal = (bus.ReadDoubleWord(mcr) & ~(halt | wakeMask)) | selfWake;
            bus.WriteDoubleWord(mcr, normal);

            LoadDeepSleepFirmware(cpu, bus, wakeIRQ);

            uint pendingAtWake = 0;
            void ObserveWakeIRQ(bool asserted)
            {
                if(asserted)
                {
                    pendingAtWake = bus.ReadDoubleWord(NvicSetPending + nvicOffset) & nvicMask;
                }
            }

            can.WakeUp.AddStateChangedHook(ObserveWakeIRQ);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                var schedule = new SleepChecks(machine);
                // A short initial grant lets the core execute WFI before peripheral observations.
                schedule.At(20, () => { });
                schedule.At(100, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "Thumb WFI enters global DeepSleep");
                    Equal(notReady | lowPower, bus.ReadDoubleWord(mcr) & modeStatus, "FlexCAN acknowledges global STOP without DOZE");
                    Equal(0, (uint)scu.FastBusFrequency, "Fast bus clock stops during DeepSleep");
                    Equal(0, (uint)scu.SourceFrequency(3), "FXOSC protocol source stops during DeepSleep");
                    Equal(ClockEnable, bus.ReadDoubleWord(clock), "IPC.CAN0 gate configuration survives DeepSleep");
                    Equal(padFunction, bus.ReadDoubleWord(instance.RxMuxRegister), "PCTR retains the selected CAN0 RX pad");
                    can.QueueReplayFrame("123#A5");
                });
                schedule.At(103, () =>
                {
                    Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "WAKINT latches with stopped clocks and WAKMSK clear");
                    bus.WriteDoubleWord(mcr, normal | softReset);
                    Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "SOFTRST preserves the wake flag during global STOP");
                    Equal(0, can.WakeUp.IsSet ? 1u : 0u, "WAKMSK clear suppresses the CAN0 wake output");
                    Equal(0, bus.ReadDoubleWord(NvicSetPending + nvicOffset) & nvicMask, "Masked wake never reaches NVIC");
                });
                schedule.At(250, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "The MCU stays asleep after a masked event");
                    Equal(BeforeWFI, bus.ReadDoubleWord(WfiResult), "Firmware has yet to continue after WFI");
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "The masked wake frame does not reach the mailbox");
                    bus.WriteDoubleWord(esr, wakeFlag);
                    bus.WriteDoubleWord(mcr, normal | wakeMask | halt);
                    Equal(halt | notReady | lowPower, bus.ReadDoubleWord(mcr) & (halt | modeStatus | freezeAck),
                        "The Freeze request remains pending throughout STOP");
                    Equal(0, can.WakeUp.IsSet ? 1u : 0u, "Enabling WAKMSK with no latched flag leaves the IRQ low");
                    rxPort.OnGPIO(instance.RxPin, false);
                });
                schedule.At(251, () => rxPort.OnGPIO(instance.RxPin, true));
                schedule.At(410, () =>
                {
                    Equal(nvicMask, pendingAtWake, "The wake output pends the dedicated CAN0 NVIC line");
                    Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "CAN0 IRQ resumes the MCU");
                    Equal(wakeFlag, bus.ReadDoubleWord(WfiResult + 4) & wakeFlag, "The Thumb handler reads the hardware wake flag");
                    Equal(AfterWFI, bus.ReadDoubleWord(WfiResult), "The core returns from the handler and continues after WFI");
                    Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "The handler acknowledges WAKINT in Active");
                    Equal(0, (uint)scu.SourceFrequency(3), "FXOSC is still starting after the core resumes");
                });
                schedule.At(410 + FxoscStartupNanoseconds / 1000, () =>
                {
                    Equal(notReady | freezeAck, bus.ReadDoubleWord(mcr) & (modeStatus | freezeAck),
                        "The resumed protocol clock acknowledges the pending Freeze request");
                    Equal(selfWake | wakeMask, bus.ReadDoubleWord(mcr) & (selfWake | wakeMask), "FlexCAN wake configuration is retained");
                    Equal(nominalTiming, bus.ReadDoubleWord(control), "CAN0 nominal timing is retained");
                    Equal(16_000_000, (uint)scu.SourceFrequency(3), "Active FXOSC returns without resetting the MCU");
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "The wake edge does not create a mailbox frame");
                    bus.WriteDoubleWord(mcr, normal | wakeMask);
                    Equal(0, bus.ReadDoubleWord(mcr) & (modeStatus | freezeAck), "Clearing HALT resumes normal operation");
                });
                schedule.At(434 + FxoscStartupNanoseconds / 1000, () => can.QueueReplayFrame("123#5A"));
                schedule.Run(600_000 + FxoscStartupNanoseconds);
                Equal(1, bus.ReadDoubleWord(flags) & 1, "CAN0 receives a separate frame after wake and bus idle");
                Equal(0x5a000000, bus.ReadDoubleWord(mailbox + 8), "Retained mailbox receives the follow-up frame");
            }
            finally
            {
                can.WakeUp.RemoveStateChangedHook(ObserveWakeIRQ);
                cpu.IsHalted = true;
            }
            CheckCAN1WakeIntegrationAfterStop(machine, cpu, nvic, scu);
            Console.WriteLine("IPK FlexCAN DeepSleep wake checked");
            Environment.ExitCode = 0;
        }

        private static void CheckCAN1WakeIntegrationAfterStop(IMachine machine, CortexM cpu, YuntuNVIC nvic, YuntuSystemClock scu)
        {
            var bus = machine.SystemBus;
            var instance = Instances[1];
            var can = (YuntuFlexCAN)machine["sysbus.can1"];
            var rxPort = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var address = instance.BaseAddress;
            var esr = address + 0x20;
            var flags = address + InterruptFlag1;
            const uint fifoEnable = 1u << 29, halt = 1u << 28, wakeMask = 1u << 26;
            const uint selfWake = 1u << 22, lowPower = 1u << 20, individualMasks = 1u << 16;
            const uint synchronized = 1u << 18, wakeFlag = 1, available = 1u << 5;

            bus.WriteDoubleWord(IPCBase + 4 * Instances[0].ClockIndex, 0);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            rxPort.OnGPIO(instance.RxPin, true);
            var frozen = (bus.ReadDoubleWord(address) & ~(0x7fu | individualMasks)) | fifoEnable | selfWake | wakeMask | 31;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s from FXOSC.
            bus.WriteDoubleWord(address + 0x34, 1u << 24); // 16 filter entries.
            bus.WriteDoubleWord(address + LegacyFifoMask, 0x3ff80000);
            bus.WriteDoubleWord(address + LegacyFilter0, 0xf1u << 19);
            bus.WriteDoubleWord(address, frozen & ~halt);
            RunFor(24_000);
            Equal(synchronized, bus.ReadDoubleWord(esr) & synchronized, "CAN1 is synchronized before STOP");

            cpu.Reset();
            LoadDeepSleepFirmware(cpu, bus, instance.WarningIRQ + 2, wakeStatusAddress: (uint)esr);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                var schedule = new SleepChecks(machine);
                schedule.At(20, () => { });
                schedule.At(100, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "The core enters DeepSleep with CAN1 enabled");
                    Equal(lowPower, bus.ReadDoubleWord(address) & lowPower, "CAN1 acknowledges STOP");
                    rxPort.OnGPIO(instance.RxPin, false);
                });
                schedule.Run(FxoscStartupNanoseconds + 300_000);
                Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "The CAN1 wake IRQ resumes the core");
                Equal(wakeFlag, bus.ReadDoubleWord(WfiResult + 4) & wakeFlag, "The CAN1 Thumb handler observes WAKINT");
                Equal(AfterWFI, bus.ReadDoubleWord(WfiResult), "The core continues after the CAN1 handler");
                Equal(0, bus.ReadDoubleWord(address) & lowPower, "LPMACK clears when CAN1 leaves STOP");
                Equal(16_000_000, (uint)scu.SourceFrequency(3), "CAN1 FXOSC is running after wake");
                Equal(0, bus.ReadDoubleWord(esr) & synchronized, "CAN1 stays unsynchronized while the waking RX remains dominant");
                Equal(0, bus.ReadDoubleWord(flags) & available, "The CAN1 wake edge does not create a FIFO frame");

                rxPort.OnGPIO(instance.RxPin, true);
                RunFor(20_000);
                Equal(0, bus.ReadDoubleWord(esr) & synchronized, "Ten recessive nominal bits do not reintegrate CAN1");
                RunFor(4_000);
                Equal(synchronized, bus.ReadDoubleWord(esr) & synchronized, "CAN1 resynchronizes after eleven recessive nominal bits");
                can.QueueReplayFrame("0F1#5A");
                RunFor(150_000);
                Equal(available, bus.ReadDoubleWord(flags) & available, "CAN1 accepts the first separate frame after resynchronization");
                Equal(0x5a000000, bus.ReadDoubleWord(address + Mailbox0 + 8), "The retained CAN1 FIFO receives the follow-up frame");
            }
            finally
            {
                cpu.IsHalted = true;
            }
        }

        public static void CheckYuntuFlexCANFilteredWake(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var esr = instance.BaseAddress + 0x20;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var padFunction = (uint)instance.RxMuxFunction << 8;
            var wakeIRQ = instance.WarningIRQ + 2;
            var nvicOffset = 4ul * (ulong)(wakeIRQ / 32);
            var nvicBit = 1u << (wakeIRQ % 32);
            const uint halt = 1u << 28, wakeMask = 1u << 26, selfWake = 1u << 22;
            const uint lowPower = 1u << 20, filteredSource = 1u << 19, doze = 1u << 18, wakeFlag = 1;

            StartFxosc(bus);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, padFunction);
            port.OnGPIO(instance.RxPin, true);
            var frozen = bus.ReadDoubleWord(mcr) | selfWake | wakeMask;
            var normal = frozen & ~halt;
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(mcr, normal | doze);
            can.SetFilteredRxLevel(false);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "WAKSRC clear ignores a filtered falling edge");
            port.OnGPIO(instance.RxPin, false);
            Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "WAKSRC clear still observes the raw RX pad");
            bus.WriteDoubleWord(esr, wakeFlag);
            bus.WriteDoubleWord(NvicClearPending + nvicOffset, nvicBit);

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(mcr, frozen | filteredSource);
            normal |= filteredSource;
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(mcr, normal | doze);
            can.SetFilteredRxLevel(false);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "Selecting a filtered level already held low creates no edge");
            can.SetFilteredRxLevel(true);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "The filtered rising edge leaves Doze intact");
            port.OnGPIO(instance.RxPin, true);
            port.OnGPIO(instance.RxPin, false);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "With WAKSRC set, a raw RX edge cannot wake CAN0");
            can.QueueReplayFrame("123#A5");
            RunFor(120_000);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "Frame replay does not supply a qualified RX edge");

            bus.WriteDoubleWord(clock, 0);
            can.SetFilteredRxLevel(false);
            bus.WriteDoubleWord(clock, ClockEnable);
            can.SetFilteredRxLevel(false);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "A filtered edge during IPC gating is not replayed");
            can.SetFilteredRxLevel(true);
            bus.WriteDoubleWord(instance.RxMuxRegister, 0);
            can.SetFilteredRxLevel(false);
            bus.WriteDoubleWord(instance.RxMuxRegister, padFunction);
            can.SetFilteredRxLevel(false);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "Selecting the RX pad does not replay a filtered edge");
            Equal(lowPower | doze, bus.ReadDoubleWord(mcr) & (lowPower | doze), "CAN0 still waits in Doze");
            Equal(0, bus.ReadDoubleWord(NvicSetPending + nvicOffset) & nvicBit, "No irrelevant edge reaches NVIC");

            can.SetFilteredRxLevel(true);
            can.SetFilteredRxLevel(false);
            Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "A filtered falling edge latches WAKINT");
            Equal(0, bus.ReadDoubleWord(mcr) & (lowPower | doze), "A filtered falling edge wakes CAN0 from Doze");
            Equal(nvicBit, bus.ReadDoubleWord(NvicSetPending + nvicOffset) & nvicBit, "Filtered wake pends the dedicated NVIC IRQ");
            bus.WriteDoubleWord(esr, wakeFlag);
            bus.WriteDoubleWord(NvicClearPending + nvicOffset, nvicBit);

            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            bus.WriteDoubleWord(0x4007e00c, 0); // DeepSleep on WFI with SLEEPDEEP.
            LoadDeepSleepFirmware(cpu, bus, wakeIRQ);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                var schedule = new SleepChecks(machine);
                schedule.At(20, () => { });
                schedule.At(100, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "Thumb WFI enters DeepSleep");
                    Equal(lowPower, bus.ReadDoubleWord(mcr) & lowPower, "CAN0 acknowledges global STOP");
                    can.SetFilteredRxLevel(false);
                    Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "A filtered level held low across sleep does not wake the core");
                    can.SetFilteredRxLevel(true);
                    can.SetFilteredRxLevel(false);
                });
                schedule.Run(250_000);
                Equal(wakeFlag, bus.ReadDoubleWord(WfiResult + 4) & wakeFlag, "The Thumb handler observes filtered WAKINT");
                Equal(AfterWFI, bus.ReadDoubleWord(WfiResult), "The qualified wake resumes the core after WFI");
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "The IRQ handler clears the filtered wake event");
            }
            finally
            {
                cpu.IsHalted = true;
            }
            Console.WriteLine("IPK FlexCAN filtered wake checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANPassiveSuspend(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var counter = address + 0x1c;
            var status = address + 0x20;
            var flags = address + InterruptFlag1;
            var send = address + Mailbox0;
            var next = send + MailboxStride;
            var receive = next + MailboxStride;
            const uint halt = 1u << 28, rx = 1u << 3, tx = 1u << 6, idle = 1u << 7;
            const uint disableSelfReception = 1u << 17;
            const uint fault = 3u << 4, passive = 1u << 4;
            const ulong frameTime = 108_000, intermission = 6000, suspend = 16_000;
            const ulong ackTime = 94_000, errorSignal = 28_000;
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);

            StartPair(129);
            RunFor(intermission);
            Equal(0, bus.ReadDoubleWord(status) & (tx | idle), "a passive transmitter still waits after intermission");
            RunFor(suspend - 1);
            Equal(0, bus.ReadDoubleWord(status) & (tx | idle), "one ns before the eighth suspend bit ends");
            RunFor(1);
            Equal(tx, bus.ReadDoubleWord(status) & (tx | idle), "second SOF follows eight suspend bits");
            RunFor(frameTime);
            Equal(3, bus.ReadDoubleWord(flags) & 3, "both mailboxes complete successfully");
            Equal(127, bus.ReadDoubleWord(counter) & 0xff, "successful transmissions decrement TEC");
            Equal(0, bus.ReadDoubleWord(status) & fault, "TEC=127 restores Error Active");
            RunFor(intermission);
            Equal(idle, bus.ReadDoubleWord(status) & (tx | idle), "the error-active transmitter returns to idle after intermission");

            StartPair(130);
            RunFor(intermission + 4000);
            can.QueueReplayFrame("456#A5"); // Lower priority than the local TX.
            RunFor(2000);
            Equal(rx, bus.ReadDoubleWord(status) & (rx | tx), "a peer can start while the passive local transmitter waits");
            RunFor(130_000);
            Equal(5, bus.ReadDoubleWord(flags) & 7, "the peer reaches its RX mailbox before the second local TX completes");
            Equal(0xa5, bus.ReadDoubleWord(receive + 8) >> 24, "the peer's payload reaches the MCU");
            RunFor(110_000);
            Equal(7, bus.ReadDoubleWord(flags) & 7, "the pending local TX completes after peer reception");
            Equal(passive, bus.ReadDoubleWord(status) & fault, "the MCU remains Error Passive at TEC=128");
            RunFor(intermission + suspend);

            Configure(130);
            can.SetHostAck(false);
            WriteTransmitMailbox(send);
            var txPort = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var txPin = instance.RxPin + 1;
            const ulong passiveFlag = 6 * 2_000; // Six recessive bits at 500 kbit/s.
            RunFor(ackTime - 1); // One arbitration slot and 46 wire bits through ACK.
            Equal(1, txPort.IsDrivingHigh(txPin) ? 1u : 0u, "passive TXD is recessive in the ACK slot");
            RunFor(1);
            const uint ackError = 1u << 13;
            Equal(ackError, bus.ReadDoubleWord(status) & ackError, "the passive TX detects a missing ACK");
            Equal(130, bus.ReadDoubleWord(counter) & 0xff, "an isolated passive transmitter retains TEC on missing ACK");
            Equal(1, txPort.IsDrivingHigh(txPin) ? 1u : 0u, "the passive error flag starts recessive");
            can.SetHostAck(true);
            RunFor(passiveFlag - 1);
            Equal(1, txPort.IsDrivingHigh(txPin) ? 1u : 0u, "the sixth passive error bit stays recessive");
            RunFor(1);
            Equal(1, txPort.IsDrivingHigh(txPin) ? 1u : 0u, "the passive error delimiter starts recessive");
            RunFor(errorSignal - passiveFlag + intermission + suspend - 1);
            Equal(0, bus.ReadDoubleWord(status) & (tx | idle), "idle stays low during a failed TX's suspension");
            RunFor(1);
            Equal(tx, bus.ReadDoubleWord(status) & (tx | idle), "the retry starts on the first bit after suspension");
            RunFor(frameTime);
            Equal(1, bus.ReadDoubleWord(flags) & 7, "the acknowledged retry completes the same mailbox");
            RunFor(intermission + suspend);

            CheckAbortedTransmission(abortBeforeError: true);
            CheckAbortedTransmission(abortBeforeError: false);

            Configure(130);
            can.SetHostAck(false);
            WriteTransmitMailbox(send);
            RunFor(ackTime);
            Equal(ackError, bus.ReadDoubleWord(status) & ackError, "the pre-reset transmission fails at ACK");
            Configure(130);
            WriteTransmitMailbox(next);
            RunFor(errorSignal + intermission);
            Equal(tx, bus.ReadDoubleWord(status) & (tx | idle), "reset discards the previous transmission's suspension");
            RunFor(frameTime);
            Equal(2, bus.ReadDoubleWord(flags) & 7, "only the post-reset request completes");
            Console.WriteLine("FlexCAN error-passive suspension and peer reception verified");
            Environment.ExitCode = 0;

            void CheckAbortedTransmission(bool abortBeforeError)
            {
                Configure(130, AbortEnable);
                can.SetHostAck(false);
                WriteTransmitMailbox(send);
                RunFor(2000);
                WriteTransmitMailbox(next);
                if(abortBeforeError)
                {
                    bus.WriteDoubleWord(send, AbortCode);
                    Equal(0, bus.ReadDoubleWord(flags) & 7, "the abort waits for the error in the active frame");
                }
                RunFor(ackTime - 2000);
                Equal(ackError, bus.ReadDoubleWord(status) & ackError, "the first frame fails at ACK");
                if(!abortBeforeError)
                {
                    bus.WriteDoubleWord(send, AbortCode);
                }
                Equal(1, bus.ReadDoubleWord(flags) & 7, "abort acknowledges only the first mailbox");
                can.SetHostAck(true);
                RunFor(errorSignal + intermission);
                Equal(0, bus.ReadDoubleWord(status) & (tx | idle), "aborting a mailbox does not end the controller's suspension");
                RunFor(suspend - 1);
                Equal(0, bus.ReadDoubleWord(status) & (tx | idle), "the second mailbox waits through the full suspension");
                RunFor(1);
                Equal(tx, bus.ReadDoubleWord(status) & (tx | idle), "the second mailbox starts after the eighth recessive bit");
                RunFor(frameTime);
                Equal(3, bus.ReadDoubleWord(flags) & 7, "only the second transmission completes after the abort");
                Equal(129, bus.ReadDoubleWord(counter) & 0xff, "the failure and abort leave TEC unchanged until the successful second frame");
                RunFor(intermission + suspend);
            }

            void StartPair(uint tec)
            {
                Configure(tec);
                WriteTransmitMailbox(send);
                RunFor(2000);
                WriteTransmitMailbox(next);
                RunFor(frameTime);
                Equal(1, bus.ReadDoubleWord(flags) & 7, "the first frame completes at EOF");
                Equal(tec - 1, bus.ReadDoubleWord(counter) & 0xff, "first acknowledged frame decrements TEC");
                Equal(passive, bus.ReadDoubleWord(status) & fault, "the first transmission leaves the controller Error Passive");
            }

            void Configure(uint tec, uint options = 0)
            {
                can.Reset();
                can.SetHostAck(true);
                var frozen = bus.ReadDoubleWord(address) | disableSelfReception | options;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s.
                bus.WriteDoubleWord(counter, tec);
                bus.WriteDoubleWord(receive + 4, 0x456u << 18);
                bus.WriteDoubleWord(receive, 0x04000000); // RX EMPTY.
                bus.WriteDoubleWord(address, frozen & ~halt);
                WaitForBusIntegration();
            }

            void WriteTransmitMailbox(ulong mailbox)
            {
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox, 0x0c010000);
            }
        }

        public static void CheckYuntuFlexCANPretendedNetworkingDeepSleep(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var matchStatus = address + 0xb08;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, lowPower = 1u << 20, matchFlag = 1u << 16, networkingEnable = 1u << 14;

            bus.WriteDoubleWord(0x4007e00c, 0);
            StartFxosc(bus, retainInDeepSleep: true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004);
            var frozen = bus.ReadDoubleWord(mcr) | networkingEnable;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 0xb00, matchFlag);
            bus.WriteDoubleWord(address + 0xb0c, 0x123u << 18);
            bus.WriteDoubleWord(address + 0xb1c, 0x7ffu << 18 | (3u << 29));
            bus.WriteDoubleWord(mailbox + 4, 0x321u << 18);
            bus.WriteDoubleWord(mailbox, 4u << 24);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            LoadDeepSleepFirmware(cpu, bus, instance.WarningIRQ + 2, wakeStatusAddress: (uint)matchStatus, wakeFlag: matchFlag,
                waitForCanReady: true);

            var schedule = new SleepChecks(machine);
            void ObserveWakeIRQ(bool asserted)
            {
                if(!asserted)
                {
                    return;
                }
                schedule.AfterNanoseconds(5999, () =>
                {
                    Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "The wake interrupt has released the CPU from DeepSleep");
                    Equal(lowPower, bus.ReadDoubleWord(mcr) & lowPower, "LPMACK is high one ns before the third intermission bit ends");
                    Equal(0, bus.ReadDoubleWord(WfiResult + 4), "The Thumb handler waits for LPMACK before reading WU_MTC");
                });
                schedule.AfterNanoseconds(6001, () =>
                    Equal(0, bus.ReadDoubleWord(mcr) & lowPower, "LPMACK is clear just after three nominal intermission bits"));
            }

            can.WakeUp.AddStateChangedHook(ObserveWakeIRQ);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                schedule.At(20, () => { });
                schedule.At(70, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "WFI enters DeepSleep with PN configured");
                    Equal(lowPower, bus.ReadDoubleWord(mcr) & lowPower, "CAN0 acknowledges low power before receiving");
                    Equal(0, (uint)scu.FastBusFrequency, "The CAN protocol engine can use FXOSC while the fast bus stops");
                    Equal(16_000_000, (uint)scu.SourceFrequency(3), "FXOSC remains available for PN");
                    can.QueueReplayFrame("124#A5");
                });
                schedule.At(230, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "An unmatched frame does not wake the Cortex-M33");
                    Equal(BeforeWFI, bus.ReadDoubleWord(WfiResult), "The Thumb program is still blocked in WFI");
                    can.QueueReplayFrame("123#5A");
                });
                schedule.At(240, () =>
                {
                    Equal(BeforeWFI, bus.ReadDoubleWord(WfiResult), "A matching frame does not wake the CPU before EOF");
                    can.QueueReplayFrame("321#7C");
                });
                schedule.At(510, () =>
                {
                    Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "CAN0 match resumes the CPU through its wake IRQ");
                    Equal(matchFlag | 0x100, bus.ReadDoubleWord(WfiResult + 4), "The Thumb handler observes WUMF and MCOUNTER");
                    Equal(AfterWFI, bus.ReadDoubleWord(WfiResult), "The Thumb program resumes execution after WFI");
                    Equal(0x100, bus.ReadDoubleWord(matchStatus), "The firmware clears only the wake flag");
                    Equal(0x5a000000, bus.ReadDoubleWord(address + 0xb48), "The matched payload survives the wake transition");
                    Equal(1, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "The first frame after intermission reaches the normal mailbox");
                    Equal(0x7c000000, bus.ReadDoubleWord(mailbox + 8), "The normal mailbox holds the follow-up payload");
                });
                schedule.Run(540_000);
            }
            finally
            {
                can.WakeUp.RemoveStateChangedHook(ObserveWakeIRQ);
                cpu.IsHalted = true;
            }
            Console.WriteLine("IPK FlexCAN Pretended Networking DeepSleep wake checked");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANLowPowerDrain(this IMachine machine, bool transmit, uint powerControl)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var rxPort = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var address = instance.BaseAddress;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, lowPower = 1u << 20, wake = (1u << 22) | (1u << 26);
            const uint idleTx = 8u << 24, sendByte = 0x0c010000, idleRx = 4u << 24;
            const uint initialId = 0x123, queuedId = 0x124;
            var powerDown = powerControl == 1;
            var standby = powerControl == 3;
            var sent = 0u;
            var lastSentId = 0u;
            void ObserveFrame(CANMessageFrame frame)
            {
                sent++;
                lastSentId = frame.Id;
            }

            power.LowPowerAcknowledgeTimeoutMicroseconds = 150;
            bus.WriteDoubleWord(0x4007e00c, powerControl);
            bus.WriteDoubleWord(0x4007c014, 5); // SIRC retained only in Standby.
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004); // Nominal 500 kbit/s.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000); // Match the exact standard identifier.
            bus.WriteDoubleWord(mailbox + 4, initialId << 18);
            bus.WriteDoubleWord(mailbox, transmit ? idleTx : idleRx);
            var normal = (bus.ReadDoubleWord(address) & ~halt) | wake;
            bus.WriteDoubleWord(address, normal);
            WaitForBusIntegration();
            bus.WriteDoubleWord(address + 8, 0); // Firmware measures the in-flight frame from this point.
            LoadDeepSleepFirmware(cpu, bus, instance.WarningIRQ + 2, waitForFrame: true);

            can.FrameSent += ObserveFrame;
            try
            {
                if(transmit)
                {
                    var queued = mailbox + MailboxStride;
                    bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                    bus.WriteDoubleWord(mailbox, sendByte);
                    bus.WriteDoubleWord(queued + 4, queuedId << 18);
                    bus.WriteDoubleWord(queued + 8, 0x5a000000);
                    bus.WriteDoubleWord(queued, sendByte);
                }
                else
                {
                    can.QueueReplayFrame("123#A5");
                }

                // The 54-bit frame enters the bus at 2 us and ends at 110 us.
                // Firmware waits for a free-running CAN timer value of 10 before WFI.
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                var schedule = new SleepChecks(machine);
                schedule.At(40, () => { });
                schedule.At(70, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u,
                        $"Low-power request during the frame (PC {cpu.PC}, SCR 0x{bus.ReadDoubleWord(0xe000ed10):x}, TIMER {bus.ReadDoubleWord(address + 8)})");
                    Equal(BeforeWFI, bus.ReadDoubleWord(WfiResult), "The core waits in WFI while the frame drains");
                    Equal(0, bus.ReadDoubleWord(address) & lowPower, "LPMACK stays clear during the frame");
                    Equal(16_000_000, (uint)scu.SourceFrequency(3), "FXOSC remains active during the frame");
                    Equal(0, power.PowerDown.IsSet ? 1u : 0u, "PowerDown is not applied while the frame is active");
                    Equal(0, bus.ReadDoubleWord(flags) & 3, "Neither mailbox has completed yet");
                });
                schedule.At(115, () =>
                {
                    Equal(1, bus.ReadDoubleWord(flags) & 3, "The first mailbox completes at EOF");
                    Equal(transmit ? 1u : 0u, sent, "Only the in-flight transmission may leave the controller");
                    Equal(0, bus.ReadDoubleWord(address) & lowPower, "LPMACK waits for the third intermission bit");
                    Equal(16_000_000, (uint)scu.SourceFrequency(3), "FXOSC stays active through intermission");
                });
                schedule.At(117, () =>
                {
                    Equal(powerDown ? 1u : 0u, power.PowerDown.IsSet ? 1u : 0u, "The requested power mode applies at bus idle");
                    if(!powerDown)
                    {
                        Equal(lowPower, bus.ReadDoubleWord(address) & lowPower, "The controller acknowledges low power at bus idle");
                    }
                    Equal(0, (uint)scu.SourceFrequency(3), "FXOSC stops after the controller acknowledges");
                    Equal(0, (uint)scu.FastBusFrequency, "The fast bus stops once the controller is idle");
                    Equal(standby ? 12_000_000u : 0, (uint)scu.SourceFrequency(2), "SIRC retention identifies Standby");
                });
                schedule.At(260, () =>
                {
                    Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "The core stays asleep before external CAN activity");
                    if(!powerDown)
                    {
                        Equal(1, bus.ReadDoubleWord(flags) & 3, "A queued mailbox cannot complete in low power");
                    }
                    Equal(transmit ? 1u : 0u, sent, "Low power emits no additional frames");
                    if(transmit)
                    {
                        Equal(initialId, lastSentId, "The original in-flight frame was transmitted");
                    }
                    else if(!powerDown)
                    {
                        Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "The in-flight receive data survived DeepSleep entry");
                    }
                    if(powerDown)
                    {
                        rxPort.OnGPIO(instance.RxPin, true);
                        rxPort.OnGPIO(instance.RxPin, false);
                        rxPort.OnGPIO(instance.RxPin, true);
                    }
                    can.QueueReplayFrame("456#B6");
                });
                schedule.Run(550_000);
                if(powerDown)
                {
                    Equal(1, power.PowerDown.IsSet ? 1u : 0u, "CAN activity leaves the MCU in PowerDown");
                    Equal(BeforeWFI, bus.ReadDoubleWord(WfiResult), "The core remains in WFI pending a WKU event");
                    Equal(0, can.WakeUp.IsSet ? 1u : 0u, "The powered-down controller has no direct wake output");
                }
                else
                {
                    Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "External CAN activity wakes the core");
                    Equal(1, bus.ReadDoubleWord(WfiResult + 4) & 1, "The interrupt handler observed the wake event");
                    Equal(AfterWFI, bus.ReadDoubleWord(WfiResult), "The core resumes after WFI");
                    Equal(0, bus.ReadDoubleWord(address) & lowPower, "LPMACK clears on wake");
                    Equal(0, (uint)scu.SourceFrequency(3), "FXOSC is still starting after the core resumes");
                    RunFor(FxoscStartupNanoseconds);
                    Equal(16_000_000, (uint)scu.SourceFrequency(3), "The active oscillator returns on wake");
                    if(transmit)
                    {
                        Equal(3, bus.ReadDoubleWord(flags) & 3, "The queued TX mailbox completes after wake");
                        Equal(2, sent, "Exactly the in-flight and queued frames are transmitted");
                        Equal(queuedId, lastSentId, "The queued frame retained its identity after wake");
                    }
                }
            }
            finally
            {
                can.FrameSent -= ObserveFrame;
                cpu.IsHalted = true;
            }
            Console.WriteLine("IPK FlexCAN low-power entry drains the active frame");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANLowPowerTimeout(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, lpmack = 1u << 20, lpack = 1u << 19;
            const uint pcuControl = 0x4007e00c, rcuStatus = 0x4007f000, regfile = 0x40061000;
            const uint lowerOuterSram = 0x1fffbffc, upperOuterSram = 0x20004000;
            const uint lowerMarker = 0x9274d521, upperMarker = 0xbe470a63, regfileMarker = 0x491836a2;
            const uint timeoutMicroseconds = 20;
            var schedule = new SleepChecks(machine);
            var checkedPendingEntry = 0u;
            var powerDownEntries = 0u;
            var resets = 0u;

            power.LowPowerAcknowledgeTimeoutMicroseconds = timeoutMicroseconds;
            bus.WriteDoubleWord(rcuStatus, bus.ReadDoubleWord(rcuStatus));
            bus.WriteDoubleWord(pcuControl, 1); // PowerDown on WFI with SLEEPDEEP.
            bus.WriteDoubleWord(regfile, regfileMarker);
            bus.WriteDoubleWord(lowerOuterSram, lowerMarker);
            bus.WriteDoubleWord(upperOuterSram, upperMarker);
            StartFxosc(bus);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004); // Nominal 500 kbit/s.
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, 8u << 24);
            bus.WriteDoubleWord(address, bus.ReadDoubleWord(address) & ~halt);
            WaitForBusIntegration();
            bus.WriteDoubleWord(address + 8, 0);
            LoadDeepSleepFirmware(cpu, bus, instance.WarningIRQ + 2, waitForFrame: true);

            nvic.InDeepSleep.AddStateChangedHook(CheckPendingEntry);
            power.PowerDown.AddStateChangedHook(ObservePowerDown);
            machine.MachineReset += CountReset;
            try
            {
                // WFI occurs after CAN TIMER reaches 10, before this 54-bit frame finishes at 110 us.
                can.SetHostAck(true);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox, 0x0c010000);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                schedule.At(40, () => { });
                schedule.Run(160_000);

                Equal(1, checkedPendingEntry, "One active transmission held the low-power request pending before the deadline");
                Equal(1, resets, "The timeout causes exactly one machine reset");
                Equal(lpack, bus.ReadDoubleWord(rcuStatus), "RCU reports the LPACK reset source");
                Equal(0, powerDownEntries, "PowerDown is never applied during the timed-out entry");
                Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "The reset clears the core's DeepSleep signal");
                Equal(regfileMarker, bus.ReadDoubleWord(regfile), "LPACK retains REGFILE");
                Equal(lowerMarker, bus.ReadDoubleWord(lowerOuterSram), "LPACK retains lower outer SRAM");
                Equal(upperMarker, bus.ReadDoubleWord(upperOuterSram), "LPACK retains upper outer SRAM");
            }
            finally
            {
                cpu.IsHalted = true;
                nvic.InDeepSleep.RemoveStateChangedHook(CheckPendingEntry);
                power.PowerDown.RemoveStateChangedHook(ObservePowerDown);
                machine.MachineReset -= CountReset;
            }
            Console.WriteLine("IPK FlexCAN active transmission LPACK timeout checked");
            Environment.ExitCode = 0;

            void CheckPendingEntry(bool asleep)
            {
                if(asleep)
                {
                    schedule.At(timeoutMicroseconds - 5, () =>
                    {
                        Equal(0, resets, "LPACK has not reset the MCU before the deadline");
                        Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "The core's DeepSleep request remains asserted");
                        Equal(BeforeWFI, bus.ReadDoubleWord(WfiResult), "The core is still waiting in WFI");
                        Equal(0, bus.ReadDoubleWord(address) & lpmack, "CAN0 withholds LPMACK while the frame is active");
                        Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "The active TX mailbox has not completed");
                        checkedPendingEntry++;
                    });
                }
            }

            void ObservePowerDown(bool active)
            {
                if(active)
                {
                    powerDownEntries++;
                }
            }

            void CountReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }
        }

        private static void LoadDeepSleepFirmware(CortexM cpu, IBusController bus, int wakeIRQ, bool waitForFrame = false,
            uint wakeStatusAddress = 0x40030020, uint wakeFlag = 1, bool waitForCanReady = false)
        {
            const uint vectorTable = 0x20000000, resetHandler = 0x20000400, wakeHandler = 0x20000500;
            bus.WriteDoubleWord(vectorTable, 0x20003000);
            bus.WriteDoubleWord(vectorTable + 4, resetHandler | 1);
            bus.WriteDoubleWord(vectorTable + (uint)(16 + wakeIRQ) * 4, wakeHandler | 1);
            var wait = waitForFrame ? @"
ldr r4, =0x40030008
wait_for_frame:
ldr r5, [r4]
cmp r5, #10
blo wait_for_frame
" : "";
            cpu.AssembleBlock(resetHandler, wait + $@"
ldr r2, =0xe000ed10
movs r3, #4
str r3, [r2]
dsb sy
isb sy
wfi
ldr r1, ={WfiResult}
movs r0, #0x55
str r0, [r1]
done:
b done
");
            var waitForReady = waitForCanReady ? @"
ldr r1, =0x40030000
wait_for_can:
ldr r0, [r1]
tst r0, #0x100000
bne wait_for_can
" : "";
            cpu.AssembleBlock(wakeHandler, waitForReady + $@"
ldr r1, ={wakeStatusAddress}
ldr r0, [r1]
ldr r2, ={WfiResult + 4}
str r0, [r2]
ldr r0, ={wakeFlag}
str r0, [r1]
bx lr
");
            cpu.VectorTableOffset = vectorTable;
            bus.WriteDoubleWord(WfiResult, BeforeWFI);
            bus.WriteDoubleWord(WfiResult + 4, 0);
            bus.WriteDoubleWord(0xe000e100 + 4ul * (ulong)(wakeIRQ / 32), 1u << (wakeIRQ % 32));
        }

        private sealed class SleepChecks
        {
            public SleepChecks(IMachine machine)
            {
                this.machine = machine;
            }

            public void At(ulong microseconds, Action check) => Schedule(TimeInterval.FromMicroseconds(microseconds), check);

            public void AfterNanoseconds(ulong nanoseconds, Action check) => Schedule(TimeInterval.FromNanoseconds(nanoseconds), check);

            private void Schedule(TimeInterval delay, Action check)
            {
                machine.ScheduleAction(delay, _ =>
                {
                    if(failure != null)
                    {
                        return;
                    }
                    try
                    {
                        check();
                    }
                    catch(RecoverableException error)
                    {
                        failure = error;
                    }
                });
            }

            public void Run(ulong nanoseconds)
            {
                RunFor(nanoseconds);
                if(failure != null)
                {
                    throw failure;
                }
            }

            private RecoverableException failure;
            private readonly IMachine machine;
        }

        private static void CheckIRQRoute(GPIO gpio, IGPIOReceiver receiver, int number, string description)
        {
            var endpoints = gpio.Endpoints;
            if(endpoints.Count != 1 || endpoints[0].Receiver != receiver || endpoints[0].Number != number)
            {
                throw new RecoverableException($"{description} IRQ is not wired to NVIC input {number}");
            }
        }

        private static void CheckLegacyFifoDMA(YuntuFlexCAN can, IBusController bus, int number)
        {
            var instance = Instances[number];
            var address = instance.BaseAddress;
            var destination = 0x20001200ul + (ulong)(32 * number);
            var prefix = $"CAN{number} Legacy RX FIFO";
            const uint frameId = 0x321, framesAvailable = 1u << 5, fifoFlags = 7u << 5;
            const uint fifoEnable = 1u << 29, dmaEnable = 1u << 15, halt = 1u << 28;
            const ulong dma = 0x40008000, descriptor = dma + 0x400;

            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var freeze = bus.ReadDoubleWord(address + ModuleConfiguration) | fifoEnable | dmaEnable;
            bus.WriteDoubleWord(address + ModuleConfiguration, freeze);
            Equal(fifoEnable | dmaEnable, bus.ReadDoubleWord(address + ModuleConfiguration) & (fifoEnable | dmaEnable),
                $"{prefix} configures DMA while frozen");
            bus.WriteDoubleWord(address + LegacyFilter0, frameId << 19);
            bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
            bus.WriteDoubleWord(address + InterruptMask1, fifoFlags);
            bus.WriteDoubleWord(address + ModuleConfiguration, freeze & ~halt);
            bus.WriteDoubleWord(address + ModuleConfiguration, freeze & ~(halt | dmaEnable));
            Equal(dmaEnable, bus.ReadDoubleWord(address + ModuleConfiguration) & dmaEnable,
                $"{prefix} rejects DMA mode change while running");

            bus.WriteByte(dma + 0x40, instance.DMARequest);
            bus.WriteDoubleWord(dma + 0x24, 1);
            bus.WriteDoubleWord(descriptor, (uint)(address + Mailbox0));
            // Four 32-bit reads per frame, wrapping to the same FIFO window for the next frame.
            bus.WriteDoubleWord(descriptor + 4, (4u << 27) | 0x02020004);
            bus.WriteDoubleWord(descriptor + 8, 16);
            bus.WriteDoubleWord(descriptor + 0x10, (uint)destination);
            bus.WriteDoubleWord(descriptor + 0x14, 0x00020004);
            bus.WriteDoubleWord(descriptor + 0x1c, 0x00020008);

            can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80 }));
            can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0x91, 0xa2, 0xb3, 0xc4, 0xd5, 0xe6, 0xf7, 0x08 }));
            Equal(framesAvailable, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable,
                $"{prefix} reports queued frames");
            Equal(1, bus.ReadDoubleWord(dma + 0x1c) & 1, $"{prefix} asserts its mapped DMA request");
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, $"{prefix} DMA suppresses the FIFO IRQ");
            var clock = IPCBase + 4 * instance.ClockIndex;
            bus.WriteDoubleWord(clock, 0);
            Equal(0, bus.ReadDoubleWord(dma + 0x1c) & 1, $"{prefix} clock gate suppresses DMA");
            can.OnFrameReceived(new CANMessageFrame(frameId, new byte[8]));
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(1, bus.ReadDoubleWord(dma + 0x1c) & 1, $"{prefix} reasserts retained request");
            bus.WriteDoubleWord(dma + 0x18, 1);
            Equal(1, bus.ReadDoubleWord(dma + 0x24) & 1, $"{prefix} DMA drained both frames");
            Equal(frameId << 18, bus.ReadDoubleWord(destination + 4), $"{prefix} first identifier");
            Equal(0x10203040, bus.ReadDoubleWord(destination + 8), $"{prefix} first payload word");
            Equal(0x50607080, bus.ReadDoubleWord(destination + 12), $"{prefix} first frame last word");
            Equal(frameId << 18, bus.ReadDoubleWord(destination + 20), $"{prefix} second identifier");
            Equal(0x91a2b3c4, bus.ReadDoubleWord(destination + 24), $"{prefix} second payload word");
            Equal(0xd5e6f708, bus.ReadDoubleWord(destination + 28), $"{prefix} second frame last word");
            Equal(0, bus.ReadDoubleWord(dma + 0x1c) & 1, $"{prefix} request drops after the final FIFO read");
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, $"{prefix} empty flag");

            can.OnFrameReceived(new CANMessageFrame(frameId, new byte[8]));
            bus.WriteDoubleWord(address + InterruptFlag1, 1);
            Equal(1, bus.ReadDoubleWord(dma + 0x1c) & 1, $"{prefix} flush blocked while running");
            bus.WriteDoubleWord(address + ModuleConfiguration, freeze);
            bus.WriteDoubleWord(address + InterruptFlag1, 1);
            Equal(0, bus.ReadDoubleWord(dma + 0x1c) & 1, $"{prefix} flush deasserts DMA while frozen");
            can.Reset();
        }

        private static void CheckFreezeAfterCurrentFrame(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var mcr = instance.BaseAddress + ModuleConfiguration;
            var flags = instance.BaseAddress + InterruptFlag1;
            var mailbox = instance.BaseAddress + Mailbox0;
            const uint freezeEnable = 1u << 30, halt = 1u << 28, freezeAck = 1u << 24;
            const uint maxMailboxMask = 0x7f;
            const uint noSelfReception = 1u << 17, txData = 0x0c010000, rxEmpty = 4u << 24;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            can.SetHostAck(true);

            uint Configure()
            {
                can.Reset();
                var frozen = (bus.ReadDoubleWord(mcr) & ~maxMailboxMask) | 1 | noSelfReception;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(instance.BaseAddress + 4, 0x01320004); // 500 kbit/s nominal.
                bus.WriteDoubleWord(mailbox, 0);
                bus.WriteDoubleWord(mailbox + MailboxStride, 0);
                return frozen;
            }

            var frozen = Configure();
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            var mb0Only = frozen & ~maxMailboxMask;
            bus.WriteDoubleWord(mcr, mb0Only & ~halt);
            Equal(1, bus.ReadDoubleWord(mcr) & maxMailboxMask, "Normal mode protects MAXMB");
            WaitForBusIntegration();
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, txData);
            RunFor(12_000); // Transmitter passed SOF, with over 70 microseconds left in the frame.
            bus.WriteDoubleWord(mailbox + MailboxStride + 4, 0x222u << 18);
            bus.WriteDoubleWord(mailbox + MailboxStride, txData);
            bus.WriteDoubleWord(mcr, mb0Only);
            Equal(0, bus.ReadDoubleWord(mcr) & freezeAck, "Freeze waits for the current TX frame");
            Equal(1, bus.ReadDoubleWord(mcr) & maxMailboxMask, "A request for Freeze still protects MAXMB before FRZACK");
            Equal(0, bus.ReadDoubleWord(flags) & 3, "Neither frame has completed at the Freeze request");
            RunFor(600_000);
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "Freeze acknowledges after that TX frame");
            Equal(1, bus.ReadDoubleWord(flags) & 3, "Freeze holds the second TX mailbox armed");
            Equal(txData & 0x0f000000, bus.ReadDoubleWord(mailbox + MailboxStride) & 0x0f000000,
                "The held mailbox keeps its transmission code");
            bus.WriteDoubleWord(mcr, frozen & ~freezeEnable);
            RunFor(600_000);
            Equal(0, bus.ReadDoubleWord(mcr) & freezeAck, "Clearing FRZ releases Freeze with HALT still set");
            Equal(3, bus.ReadDoubleWord(flags) & 3, "The held TX mailbox completes after leaving Freeze");

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(mcr, mb0Only);
            Equal(0, bus.ReadDoubleWord(mcr) & maxMailboxMask, "An acknowledged Freeze accepts the new MAXMB");
            bus.WriteDoubleWord(mcr, mb0Only & ~halt);
            bus.WriteDoubleWord(flags, 3);
            bus.WriteDoubleWord(mailbox + MailboxStride, txData);
            RunFor(200_000);
            Equal(0, bus.ReadDoubleWord(flags) & 2, "The mailbox beyond the new MAXMB stays inactive");

            frozen = Configure();
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, txData);
            bus.WriteDoubleWord(mcr, frozen); // The selected mailbox has yet to send SOF.
            RunFor(600_000);
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "Freeze acknowledges with a selected mailbox before SOF");
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Freeze holds the selected mailbox before SOF");
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            RunFor(600_000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The selected mailbox completes after leaving Freeze");

            frozen = Configure();
            bus.WriteDoubleWord(instance.BaseAddress + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#0102030405060708");
            RunFor(12_000);
            bus.WriteDoubleWord(mcr, frozen);
            Equal(0, bus.ReadDoubleWord(mcr) & freezeAck, "Freeze waits for the current RX frame");
            Equal(0, bus.ReadDoubleWord(flags) & 1, "The RX mailbox remains pending during its frame");
            RunFor(600_000);
            Equal(freezeAck, bus.ReadDoubleWord(mcr) & freezeAck, "Freeze acknowledges after the RX frame");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The frame that began before Freeze reaches its RX mailbox");
            Equal(0x01020304, bus.ReadDoubleWord(mailbox + 8), "Freeze preserves the received payload");
            can.Reset();
        }

        private static void CheckModuleDisableAfterCurrentFrame(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint disable = 1u << 31, halt = 1u << 28, notReady = 1u << 27, lowPower = 1u << 20;
            const uint softReset = 1u << 25;
            const uint mode = disable | notReady | lowPower, txData = 0x0c010000, rxEmpty = 4u << 24;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            can.SetHostAck(true);

            uint Configure()
            {
                can.Reset();
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | 1 | (1u << 17); // Two MBs, no self-reception.
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s.
                bus.WriteDoubleWord(mailbox, 0);
                bus.WriteDoubleWord(mailbox + MailboxStride, 0);
                return frozen;
            }

            var running = Configure() & ~halt;
            bus.WriteDoubleWord(address, running);
            WaitForBusIntegration();
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, txData);
            RunFor(12_000);
            bus.WriteDoubleWord(mailbox + MailboxStride + 4, 0x222u << 18);
            bus.WriteDoubleWord(mailbox + MailboxStride, txData);
            bus.WriteDoubleWord(address, running | disable);
            Equal(disable, bus.ReadDoubleWord(address) & mode, "MDIS is pending while the current TX is in flight");
            RunFor(300_000);
            Equal(mode, bus.ReadDoubleWord(address) & mode, "LPMACK follows the current TX");
            Equal(1, bus.ReadDoubleWord(flags) & 3, "The already armed second transmitter stays queued in Module Disable");
            bus.WriteDoubleWord(address, running);
            RunFor(300_000);
            Equal(0, bus.ReadDoubleWord(address) & mode, "Clearing MDIS releases the low-power acknowledgement");
            Equal(3, bus.ReadDoubleWord(flags) & 3, "The queued transmission resumes after re-enabling the module");

            running = Configure() & ~halt;
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(address, running);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#0102030405060708");
            RunFor(12_000);
            bus.WriteDoubleWord(address, running | disable);
            Equal(disable, bus.ReadDoubleWord(address) & mode, "MDIS is pending while RX is in flight");
            bus.WriteDoubleWord(address, running);
            Equal(0, bus.ReadDoubleWord(address) & mode, "Clearing MDIS cancels the pending request");
            bus.WriteDoubleWord(address, running | disable);
            RunFor(300_000);
            Equal(mode, bus.ReadDoubleWord(address) & mode, "LPMACK follows the current RX");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The active RX mailbox completes before Module Disable");
            Equal(0x01020304, bus.ReadDoubleWord(mailbox + 8), "Module Disable preserves the completed frame data");
            bus.WriteDoubleWord(address, running | disable | softReset);
            Equal(mode, bus.ReadDoubleWord(address) & mode, "SOFTRST does not leave Module Disable");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "SOFTRST preserves the pending RX flag while disabled");
            bus.WriteDoubleWord(address, running | softReset);
            Equal(0, bus.ReadDoubleWord(address) & mode, "Clearing MDIS releases Module Disable");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "SOFTRST requires a separate write after leaving Module Disable");
            CompleteSoftwareReset(bus, address, running);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "SOFTRST clears the pending RX flag once enabled");
            can.Reset();
        }

        private static void CheckFreezeOnlyFields(YuntuFlexCAN can, IBusController bus, ulong address, string name)
        {
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var fdctrl = address + 0xc00;
            var individualMask = address + ReceiveIndividualMask;
            const uint freezeEnable = 1u << 30, halt = 1u << 28, freezeAck = 1u << 24, disable = 1u << 31;
            const uint filterCountMask = 0xfu << 24, filters16 = 1u << 24;
            const uint regionSizeMask = 3u << 16, payload32 = 2u << 16;
            var frozen = bus.ReadDoubleWord(mcr);
            var control = bus.ReadDoubleWord(ctrl2);

            void CheckFields(uint expectedAbort, uint expectedFilterCount, uint expectedRegionSize, string mode)
            {
                Equal(expectedAbort, bus.ReadDoubleWord(mcr) & AbortEnable, $"{name} {mode} MCR.AEN");
                Equal(expectedFilterCount, bus.ReadDoubleWord(ctrl2) & filterCountMask, $"{name} {mode} CTRL2.RFFN");
                Equal(expectedRegionSize, bus.ReadDoubleWord(fdctrl) & regionSizeMask, $"{name} {mode} FDCTRL.MBDSR0");
            }

            bus.WriteDoubleWord(mcr, frozen | AbortEnable);
            bus.WriteDoubleWord(ctrl2, control | filters16);
            bus.WriteDoubleWord(fdctrl, payload32);
            bus.WriteDoubleWord(individualMask, MaskPattern);
            CheckFields(AbortEnable, filters16, payload32, "Freeze accepts writes");

            var running = frozen & ~halt;
            bus.WriteDoubleWord(mcr, running | AbortEnable);
            Equal(freezeEnable, bus.ReadDoubleWord(mcr) & (freezeEnable | freezeAck), $"{name} Normal keeps FRZ set without FRZACK");
            bus.WriteDoubleWord(mcr, running);
            bus.WriteDoubleWord(ctrl2, control);
            bus.WriteDoubleWord(fdctrl, 0);
            bus.WriteDoubleWord(individualMask, uint.MaxValue);
            Equal(0, bus.ReadDoubleWord(individualMask), $"{name} Normal blocks CPU reads of RXIMR");
            CheckFields(AbortEnable, filters16, payload32, "Normal blocks writes");

            var disabled = frozen | disable;
            bus.WriteDoubleWord(mcr, disabled | AbortEnable);
            Equal(disable | freezeEnable, bus.ReadDoubleWord(mcr) & (disable | freezeEnable | freezeAck),
                $"{name} Module Disable keeps FRZ set without FRZACK");
            bus.WriteDoubleWord(mcr, disabled);
            bus.WriteDoubleWord(ctrl2, control);
            bus.WriteDoubleWord(fdctrl, 0);
            bus.WriteDoubleWord(individualMask, 0);
            Equal(0, bus.ReadDoubleWord(individualMask), $"{name} Module Disable blocks CPU reads of RXIMR");
            CheckFields(AbortEnable, filters16, payload32, "Module Disable blocks writes");

            bus.WriteDoubleWord(mcr, frozen | AbortEnable);
            Equal(freezeEnable | freezeAck, bus.ReadDoubleWord(mcr) & (freezeEnable | freezeAck), $"{name} returns to Freeze");
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(ctrl2, control);
            bus.WriteDoubleWord(fdctrl, 0);
            CheckFields(0, 0, 0, "Freeze accepts writes again");
            Equal(MaskPattern, bus.ReadDoubleWord(individualMask), $"{name} RXIMR preserves the Freeze write");
            CompleteSoftwareReset(bus, mcr, frozen);
            Equal(MaskPattern, bus.ReadDoubleWord(individualMask), $"{name} RXIMR RAM survives SOFTRST");
            can.Reset();
            Equal(MaskPattern, bus.ReadDoubleWord(individualMask), $"{name} RXIMR RAM survives module reset");
            bus.WriteDoubleWord(individualMask, 0);
        }

        private static void CheckEnhancedFifoMemory(YuntuFlexCAN can, IBusController bus, ulong address)
        {
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var firstWord = address + 0x2000;
            var lastWord = address + 0x29fc;
            const uint halt = 1u << 28, writeMemoryInFreeze = 1u << 28;
            const uint firstPattern = 0x12345678, lastPattern = 0xaabbccdd;
            var frozen = bus.ReadDoubleWord(mcr);
            var control = bus.ReadDoubleWord(ctrl2);

            bus.WriteDoubleWord(firstWord, uint.MaxValue);
            bus.WriteDoubleWord(ctrl2, control | writeMemoryInFreeze);
            Equal(writeMemoryInFreeze, bus.ReadDoubleWord(ctrl2) & writeMemoryInFreeze, "WRMFRZ is writable in Freeze");
            Equal(0, bus.ReadDoubleWord(firstWord), "FIFO RAM write requires WRMFRZ");
            bus.WriteDoubleWord(firstWord, firstPattern);
            bus.WriteDoubleWord(lastWord, lastPattern);
            bus.WriteByte(lastWord + 2, 0x11);
            Equal(firstPattern, bus.ReadDoubleWord(firstWord), "first FIFO RAM word");
            Equal(0xaa11ccdd, bus.ReadDoubleWord(lastWord), "last FIFO RAM word and byte lane");
            Equal(0x11, bus.ReadByte(lastWord + 2), "byte reads use the same FIFO RAM");

            bus.WriteDoubleWord(mcr, frozen & ~halt);
            bus.WriteDoubleWord(ctrl2, control);
            Equal(writeMemoryInFreeze, bus.ReadDoubleWord(ctrl2) & writeMemoryInFreeze, "Normal mode preserves WRMFRZ");
            Equal(0, bus.ReadDoubleWord(lastWord), "raw FIFO RAM is hidden in Normal mode");
            bus.WriteDoubleWord(lastWord, 0);
            bus.WriteDoubleWord(mcr, frozen);
            Equal(0xaa11ccdd, bus.ReadDoubleWord(lastWord), "Normal mode cannot write raw FIFO RAM");

            can.Reset();
            Equal(0, bus.ReadDoubleWord(ctrl2) & writeMemoryInFreeze, "module reset clears WRMFRZ");
            bus.WriteDoubleWord(ctrl2, control | writeMemoryInFreeze);
            Equal(firstPattern, bus.ReadDoubleWord(firstWord), "module reset preserves FIFO RAM contents");
            for(var offset = firstWord; offset <= lastWord; offset += 4)
            {
                bus.WriteDoubleWord(offset, 0);
            }
            Equal(0, bus.ReadDoubleWord(firstWord) | bus.ReadDoubleWord(lastWord), "SDK initialization clears both ends of FIFO RAM");
            bus.WriteDoubleWord(ctrl2, control);
        }

        private static void CheckEnhancedFifo(YuntuFlexCAN can, IBusController bus, int number)
        {
            var instance = Instances[number];
            var address = instance.BaseAddress;
            var fifoIRQ = instance.WarningIRQ + 3;
            var pending = NvicSetPending + (ulong)(fifoIRQ / 32) * sizeof(uint);
            var clearPending = NvicClearPending + (ulong)(fifoIRQ / 32) * sizeof(uint);
            var irqBit = 1u << (fifoIRQ % 32);
            var control = address + 0xc0c;
            var interrupts = address + 0xc10;
            var status = address + 0xc14;
            var output = address + 0x2000;
            var filters = address + 0x3000;
            const uint enable = 1u << 31, fifoClear = 1u << 27, halt = 1u << 28;
            const uint dataAvailable = 1u << 28, watermark = 1u << 29, overflow = 1u << 30, underflow = 1u << 31;
            const uint extended = 0x048e3456, standard = 0x123;
            const uint controlValue = enable | (1u << 16) | (2u << 8) | 1; // One EFF pair, four SFF entries, watermark 2.
            var frozen = bus.ReadDoubleWord(address + ModuleConfiguration) | (1u << 11); // FDEN
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(control, controlValue);
            bus.WriteDoubleWord(filters, extended);
            bus.WriteDoubleWord(filters + 4, 0x3fffffff); // Match extended ID and RTR=0.
            bus.WriteDoubleWord(filters + 8, (standard << 16) | 0xfff);
            bus.WriteDoubleWord(filters + 12, (1u << 30) | (0x205u << 16) | 0xa00); // Inclusive 0x200–0x205, data only.
            bus.WriteDoubleWord(filters + 16, (2u << 30) | (0x300u << 16) | 0xb03); // DATA 0x300 or RTR 0x303.
            bus.WriteDoubleWord(filters + 20, uint.MaxValue);
            bus.WriteDoubleWord(interrupts, watermark | overflow | underflow);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
            bus.WriteDoubleWord(control, 0);
            Equal(controlValue, bus.ReadDoubleWord(control), "ERF configuration locked in Normal mode");
            bus.WriteDoubleWord(filters + 8, uint.MaxValue);
            Equal(0, bus.ReadDoubleWord(filters + 8), "ERF filter RAM hidden in Normal mode");

            can.OnFrameReceived(new CANMessageFrame(0x197, new byte[] { 0x99 }));
            Equal(0x20000, bus.ReadDoubleWord(status), "ERF discards unmatched identifier");
            can.OnFrameReceived(new CANMessageFrame(extended,
                new byte[] { 0xa1, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xa0, 0xb0, 0xc0 },
                extendedFormat: true, fdFormat: true, bitRateSwitch: true));
            Equal(dataAvailable | 1, bus.ReadDoubleWord(status), "first ERF frame below watermark");
            Equal(0, can.EnhancedFifoIRQ.IsSet ? 1u : 0u, "watermark IRQ remains low below threshold");
            Equal(0, bus.ReadDoubleWord(pending) & irqBit, $"CAN{number} stays below the NVIC watermark interrupt threshold");
            can.OnFrameReceived(new CANMessageFrame(standard, new byte[] { 0xd2 }));
            Equal(dataAvailable | watermark | 2, bus.ReadDoubleWord(status), "second ERF frame reaches watermark");
            Equal(1, can.EnhancedFifoIRQ.IsSet ? 1u : 0u, "watermark IRQ asserted");
            Equal(irqBit, bus.ReadDoubleWord(pending) & irqBit, $"CAN{number} watermark reaches NVIC IRQ {fifoIRQ}");
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1), "the enhanced FIFO does not set a mailbox flag");
            Equal(0xc0690000, bus.ReadDoubleWord(output) & 0xe07f0000, "ERF FD, BRS, IDE and DLC metadata");
            Equal(extended, bus.ReadDoubleWord(output + 4), "ERF retains full extended identifier");
            Equal(0xa1203040, bus.ReadDoubleWord(output + 8), "ERF first payload word");
            Equal(0x90a0b0c0, bus.ReadDoubleWord(output + 16), "ERF last payload word");
            Equal(0, bus.ReadDoubleWord(output + 20), "ERF IDHIT directly follows 12-byte payload");
            var ctrl2 = address + 0x34;
            var normalControl = bus.ReadDoubleWord(ctrl2);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(ctrl2, normalControl | (1u << 28));
            Equal(0xa1203040, bus.ReadDoubleWord(output + 8), "first queued frame is stored in raw FIFO RAM");
            Equal(0xd2000000, bus.ReadDoubleWord(output + 0x80 + 8), "second queued frame occupies the next 32-word slot");
            bus.WriteDoubleWord(ctrl2, normalControl);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
            bus.WriteDoubleWord(status, watermark);
            Equal(dataAvailable | 2, bus.ReadDoubleWord(status), "W1C watermark leaves both frames");
            bus.WriteDoubleWord(clearPending, irqBit);
            Equal(0, bus.ReadDoubleWord(pending) & irqBit, "the shared IRQ clears after servicing the watermark");
            bus.WriteDoubleWord(interrupts, dataAvailable | watermark | overflow | underflow);
            Equal(irqBit, bus.ReadDoubleWord(pending) & irqBit, "unmasking ERFDA signals the already queued frames");
            bus.WriteDoubleWord(interrupts, watermark | overflow | underflow);
            bus.WriteDoubleWord(clearPending, irqBit);
            Equal(0, bus.ReadDoubleWord(pending) & irqBit, "masking ERFDA releases its contribution to the shared IRQ");
            bus.WriteDoubleWord(status, dataAvailable);
            Equal(dataAvailable | 1, bus.ReadDoubleWord(status), "W1C ERFDA advances and reasserts");
            Equal(standard << 18, bus.ReadDoubleWord(output + 4), "second frame occupies output");
            Equal(0xd2000000, bus.ReadDoubleWord(output + 8), "ERF preserves short data payload");

            can.OnFrameReceived(new CANMessageFrame(0x205, new byte[] { 0x77 }));
            can.OnFrameReceived(new CANMessageFrame(0x303, new byte[2], remoteFrame: true));
            Equal(3, bus.ReadDoubleWord(status) & 63, "ERF accepts upper range boundary and second dual match");
            bus.WriteDoubleWord(status, fifoClear);
            Equal(3, bus.ReadDoubleWord(status) & 63, "ERFCLR ignored outside Freeze");
            for(var i = 0; i < 18; i++)
            {
                can.OnFrameReceived(new CANMessageFrame(0x200, new byte[] { (byte)i }));
            }
            Equal(overflow | 0x10000 | 20, bus.ReadDoubleWord(status) & (overflow | 0x1003f), "ERF capacity and overflow");
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(ctrl2, normalControl | (1u << 28));
            Equal(0x10000000, bus.ReadDoubleWord(output + 8), "the last accepted frame wraps to the first RAM slot");
            bus.WriteDoubleWord(ctrl2, normalControl);
            Equal(0xd2000000, bus.ReadDoubleWord(output + 8), "the oldest queued frame still owns the output");
            bus.WriteDoubleWord(status, fifoClear);
            Equal(overflow | 0x20000, bus.ReadDoubleWord(status) & (overflow | 0x2003f), "ERFCLR empties and preserves flags");
            bus.WriteDoubleWord(status, overflow | watermark | dataAvailable);
            bus.WriteDoubleWord(clearPending, irqBit);
            Equal(0, bus.ReadDoubleWord(output), "empty ERF read");
            Equal(underflow | 0x20000, bus.ReadDoubleWord(status), "empty ERF read raises underflow");
            Equal(irqBit, bus.ReadDoubleWord(pending) & irqBit, $"CAN{number} underflow reaches the shared IRQ");
            bus.WriteDoubleWord(status, underflow);
            Equal(0, can.EnhancedFifoIRQ.IsSet ? 1u : 0u, "W1C clears underflow interrupt");
            bus.WriteDoubleWord(clearPending, irqBit);

            CheckEnhancedFifoDMA(can, bus, instance.DMARequest, address, frozen, controlValue);
            Equal(0, bus.ReadDoubleWord(pending) & irqBit, "ERF DMA traffic leaves the shared NVIC IRQ clear");
            can.Reset();
            Equal(extended, bus.ReadDoubleWord(filters), "ERF filter RAM survives reset");
            Equal(0, bus.ReadDoubleWord(control), "ERF control resets");
        }

        private static void CheckEnhancedFifoDMA(YuntuFlexCAN can, IBusController bus, byte request,
            ulong address, uint frozen, uint controlValue)
        {
            const uint dmaEnable = 1u << 15, halt = 1u << 28;
            const ulong dma = 0x40008000, descriptor = dma + 0x400, destination = 0x20001600;
            const uint dataAvailable = 1u << 28, watermark = 1u << 29;
            var status = address + 0xc14;
            var output = address + 0x2000;
            var control2 = address + 0x34;
            bus.WriteDoubleWord(control2, (bus.ReadDoubleWord(control2) & ~(3u << 6)) | (2u << 6));
            bus.WriteDoubleWord(address + 0xc0c, controlValue | (7u << 26)); // Advance when DMA reads the timestamp.
            bus.WriteDoubleWord(address + 0xc10, dataAvailable | watermark);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen | dmaEnable);
            bus.WriteDoubleWord(address + ModuleConfiguration, (frozen | dmaEnable) & ~halt);
            bus.WriteByte(dma + 0x40, request);
            bus.WriteDoubleWord(dma + 0x24, 1);
            bus.WriteDoubleWord(descriptor, (uint)output);
            bus.WriteDoubleWord(descriptor + 4, (5u << 27) | 0x02020004);
            bus.WriteDoubleWord(descriptor + 8, 32);
            bus.WriteDoubleWord(descriptor + 0x10, (uint)destination);
            bus.WriteDoubleWord(descriptor + 0x14, 0x00020004);
            bus.WriteDoubleWord(descriptor + 0x1c, 0x00020008);

            can.ConfigureHighResolutionTimer(1_000_000, 0x11223344);
            can.OnFrameReceived(new CANMessageFrame(0x123,
                new byte[16] { 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0, 0, 0, 0, 0 }, fdFormat: true));
            Equal(0, bus.ReadDoubleWord(dma + 0x1c) & 1, "ERF DMA waits for watermark");
            can.ConfigureHighResolutionTimer(1_000_000, 0x55667788);
            can.OnFrameReceived(new CANMessageFrame(0x123,
                new byte[16] { 9, 10, 11, 12, 13, 14, 15, 16, 0, 0, 0, 0, 0, 0, 0, 0 }, fdFormat: true));
            Equal(1, bus.ReadDoubleWord(dma + 0x1c) & 1, "ERF watermark asserts DMA");
            Equal(0, can.EnhancedFifoIRQ.IsSet ? 1u : 0u, "ERF data and watermark IRQ suppressed during DMA");
            bus.WriteDoubleWord(status, dataAvailable);
            Equal(watermark | 2, bus.ReadDoubleWord(status), "clearing ERFDA in DMA mode preserves both frames");
            Equal(1, bus.ReadDoubleWord(dma + 0x1c) & 1, "clearing ERFDA leaves the watermark DMA request asserted");
            bus.WriteDoubleWord(dma + 0x18, 1);
            Equal(0x01020304, bus.ReadDoubleWord(destination + 8), "ERF DMA copies first FIFO frame");
            Equal(0x11223344, bus.ReadDoubleWord(destination + 28), "ERF DMA copies the first capture before advancing");
            Equal(dataAvailable | 1, bus.ReadDoubleWord(status), "DMA last word restores ERFDA for the remaining frame and drops watermark");
            Equal(0, bus.ReadDoubleWord(dma + 0x24) & 1, "ERF DMA pauses with one frame pending");
            can.OnFrameReceived(new CANMessageFrame(0x123, new byte[16], fdFormat: true));
            Equal(0x090a0b0c, bus.ReadDoubleWord(destination + 40), "ERF DMA resumes with second FIFO frame");
            Equal(0x55667788, bus.ReadDoubleWord(destination + 60), "ERF DMA retains the second frame's capture");
            Equal(1, bus.ReadDoubleWord(dma + 0x24) & 1, "ERF DMA finishes after second transfer");

            can.OnFrameReceived(new CANMessageFrame(0x123, new byte[16], fdFormat: true));
            can.OnFrameReceived(new CANMessageFrame(0x123, new byte[16], fdFormat: true));
            bus.WriteDoubleWord(status, dataAvailable | watermark);
            Equal(3, bus.ReadDoubleWord(status), "clearing DMA status flags leaves three frames queued");
            Equal(0, bus.ReadDoubleWord(dma + 0x1c) & 1, "W1C deasserts the hardware DMA request");
            bus.WriteDoubleWord(dma + 0x20, 1); // Issue one DMA transfer while the hardware request is low.
            Equal(dataAvailable | watermark | 2, bus.ReadDoubleWord(status),
                "DMA last word restores both status flags when the queue remains at the watermark");
            Equal(1, bus.ReadDoubleWord(dma + 0x1c) & 1, "restored watermark asserts the hardware request again");
            can.ConfigureHighResolutionTimer(0);
        }

        private static void CheckControllerTimer(YuntuFlexCAN can, IBusController bus, int number)
        {
            var instance = Instances[number];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var timer = address + 8;
            var control1 = address + 4;
            var control2 = address + 0x34;
            var prefix = $"CAN{number} TIMER";
            const uint halt = 1u << 28, moduleDisable = 1u << 31, doze = 1u << 18;
            const uint peripheralClock = 1u << 13, externalTick = 1u << 15;
            const uint oscillatorTiming = 0x01320004; // 2 × 16 Tq = 2 µs at 16 MHz.
            const uint fastBusTiming = 0x02320004; // 3 × 16 Tq = 1 µs at 48 MHz.
            var frozen = bus.ReadDoubleWord(address + ModuleConfiguration);
            var running = frozen & ~halt;

            bus.WriteDoubleWord(control1, oscillatorTiming);
            bus.WriteDoubleWord(timer, 0xfffe);
            RunFor(4000);
            Equal(0xfffe, bus.ReadDoubleWord(timer), $"{prefix} writable while frozen");
            bus.WriteDoubleWord(address + ModuleConfiguration, running);
            RunFor(1999);
            Equal(0xfffe, bus.ReadDoubleWord(timer), $"{prefix} before first FXOSC bit");
            RunFor(1);
            Equal(0xffff, bus.ReadDoubleWord(timer), $"{prefix} reaches 0xffff");
            RunFor(2000);
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} wraps after 0xffff");
            RunFor(500);
            bus.WriteDoubleWord(clock, 0);
            RunFor(20000);
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} pauses with CLKEN cleared");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(1499);
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} retains fractional phase across gate");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(timer), $"{prefix} resumes at remaining bit boundary");

            bus.WriteDoubleWord(control1, peripheralClock);
            Equal(0, bus.ReadDoubleWord(control1) & peripheralClock, $"{prefix} CLKSRC is protected while running");
            Equal(oscillatorTiming, bus.ReadDoubleWord(control1), $"{prefix} bit timing is protected while running");
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen | moduleDisable);
            bus.WriteDoubleWord(control1, oscillatorTiming | peripheralClock);
            Equal(peripheralClock, bus.ReadDoubleWord(control1) & peripheralClock, $"{prefix} CLKSRC writes in Module Disable");
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(control1, fastBusTiming | peripheralClock);
            bus.WriteDoubleWord(timer, 0);
            bus.WriteDoubleWord(address + ModuleConfiguration, running);
            RunFor(4000);
            Equal(4, bus.ReadDoubleWord(timer), $"{prefix} Fast Bus source");
            can.ExternalTimerTick();
            Equal(4, bus.ReadDoubleWord(timer), $"{prefix} internal mode ignores external ticks");

            var internalTick = bus.ReadDoubleWord(control2);
            bus.WriteDoubleWord(control2, internalTick | externalTick);
            Equal(0, bus.ReadDoubleWord(control2) & externalTick, $"{prefix} TIMER_SRC writes require Freeze");
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(control2, internalTick | externalTick);
            bus.WriteDoubleWord(address + ModuleConfiguration, running);
            RunFor(4000);
            Equal(4, bus.ReadDoubleWord(timer), $"{prefix} external mode waits for external ticks");
            bus.WriteDoubleWord(timer, 0xffff);
            can.ExternalTimerTick();
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} external tick wraps the counter");
            can.ExternalTimerTick();
            bus.WriteDoubleWord(clock, 0);
            can.ExternalTimerTick();
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(1, bus.ReadDoubleWord(timer), $"{prefix} gated IPC discards external ticks");
            foreach(var (configuration, mode) in new[] { (running | doze, "Doze"),
                (running | moduleDisable, "Module Disable"), (frozen, "Freeze") })
            {
                bus.WriteDoubleWord(address + ModuleConfiguration, configuration);
                can.ExternalTimerTick();
                Equal(1, bus.ReadDoubleWord(timer), $"{prefix} {mode} discards external ticks");
                bus.WriteDoubleWord(address + ModuleConfiguration, running);
            }
            can.ExternalTimerTick();
            Equal(2, bus.ReadDoubleWord(timer), $"{prefix} external counting resumes");
            CompleteSoftwareReset(bus, address + ModuleConfiguration, frozen);
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} software reset clears counter");
            Equal(fastBusTiming | peripheralClock, bus.ReadDoubleWord(control1), $"{prefix} software reset retains clock setup");
            can.Reset();
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} reset clears counter");
            bus.WriteDoubleWord(control1, 0x01190003); // 22 PE cycles, 1375 ns at 16 MHz.
            bus.WriteDoubleWord(address + ModuleConfiguration, running);
            RunFor(1374);
            Equal(0, bus.ReadDoubleWord(timer), $"{prefix} waits for all 22 source cycles");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(timer), $"{prefix} avoids integer bitrate truncation");
            can.Reset();
            bus.WriteDoubleWord(clock, 0);
        }

        private static void StartFxosc(IBusController bus, bool retainInDeepSleep = false)
        {
            bus.WriteDoubleWord(FxoscControl, retainInDeepSleep ? FxoscEnableInActive | 2u : FxoscEnableInActive);
            RunFor(FxoscStartupNanoseconds);
        }

        private static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void WaitForBusIntegration(ulong nominalBitNanoseconds = 2_000)
            => RunFor(11 * nominalBitNanoseconds);

        private static void CompleteSoftwareReset(IBusController bus, ulong mcr, uint configuration)
        {
            const uint softReset = 1u << 25;
            bus.WriteDoubleWord(mcr, configuration | softReset);
            Equal(softReset, bus.ReadDoubleWord(mcr) & softReset, "the controller accepts the reset request");
            RunFor(1_000);
            Equal(0, bus.ReadDoubleWord(mcr) & softReset, "the controller completes the reset");
        }

        private static void CheckClassicTransmission(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, moduleDisable = 1u << 31, frameId = 0x123;
            CANMessageFrame outgoing = null;
            var transmitted = 0u;
            can.FrameSent += frame =>
            {
                outgoing = frame;
                transmitted++;
            };
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(clock, ClockEnable);
            var frozen = bus.ReadDoubleWord(address + ModuleConfiguration);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen | moduleDisable);
            bus.WriteDoubleWord(address + 4, 0); // Select FXOSC while MDIS is asserted.

            // The format, CRC and stuffing of 123#A5 yield 54 wire bits through EOF.
            var bitPeriods = new (uint Timing, ulong Completion)[] { (0x01320004, 110000), (0x00320004, 56000) };
            foreach(var period in bitPeriods)
            {
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
                bus.WriteDoubleWord(address + 4, period.Timing);
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
                WaitForBusIntegration(period.Timing == 0x01320004 ? 2_000ul : 1_000ul);
                bus.WriteDoubleWord(address + InterruptFlag1, 1);
                bus.WriteDoubleWord(clock, 0);
                bus.WriteDoubleWord(mailbox + 4, frameId << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox, 0x0c010000); // TX DATA, DLC 1.
                var prior = transmitted;
                RunFor(120000);
                Equal(prior, transmitted, "closed CAN gate holds armed TX mailbox");
                Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "closed CAN gate holds completion flag");
                bus.WriteDoubleWord(clock, ClockEnable);
                RunFor(period.Completion - 1);
                Equal(prior, transmitted, "CAN TX remains pending one ns before EOF");
                RunFor(1);
                Equal(prior + 1, transmitted, "CAN TX reaches EOF at configured bit rate");
                Equal(frameId, outgoing.Id, "transmitted classic frame identifier");
                Equal(0xa5, outgoing.Data[0], "transmitted classic frame payload");
                Equal(1, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "mailbox IFLAG at EOF");
                RunFor(6000);
            }

            var txPort = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var txMask = 1u << (instance.RxPin + 1);
            const uint pullUp = 3;
            const ulong activeFlag = 6 * 1_000; // Six dominant bits at 1 Mbit/s.
            // A released pad would read high, so only a driven dominant level passes.
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, ((uint)instance.RxMuxFunction << 8) | pullUp);
            can.SetHostAck(false);
            bus.WriteDoubleWord(address + InterruptFlag1, 1);
            bus.WriteDoubleWord(mailbox, 0x0c010077);
            RunFor(47999);
            Equal(0, bus.ReadDoubleWord(address + 0x1c) & 0xff, "CAN TEC stays clear before ACK slot ends");
            Equal(txMask, txPort.ReadDoubleWord(0x10) & txMask, "TXD is recessive one ns before the ACK slot ends");
            RunFor(1);
            Equal(8, bus.ReadDoubleWord(address + 0x1c) & 0xff, "CAN TEC increments at unacknowledged 1 Mbit/s ACK slot");
            Equal(0, txPort.ReadDoubleWord(0x10) & txMask, "the active error flag starts dominant at the end of ACK");
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "failed attempt does not complete mailbox");
            Equal(0x77, bus.ReadDoubleWord(mailbox) & 0xffff, "Failed attempt leaves the TX timestamp untouched");
            can.SetHostAck(true);
            bus.WriteDoubleWord(address + 8, 0x5500);
            RunFor(activeFlag - 1);
            Equal(0, txPort.ReadDoubleWord(0x10) & txMask, "the sixth active error bit stays dominant");
            RunFor(1);
            Equal(txMask, txPort.ReadDoubleWord(0x10) & txMask, "TXD returns recessive at the error delimiter");
            RunFor(19_000 - activeFlag); // Complete the 17 error/idle bits and two header bits of the retry.
            bus.WriteDoubleWord(address + 8, 0x6600);
            RunFor(51999);
            Equal(2, transmitted, "CAN retry still pending before 17 error/idle plus 54 frame bits");
            RunFor(1);
            Equal(3, transmitted, "CAN retry completes after error/idle and frame at 1 Mbit/s");
            Equal(0x5513, bus.ReadDoubleWord(mailbox) & 0xffff, "Successful TX publishes the retry's header timestamp");
        }

        private static void CheckBusActivityStatus(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var status = address + 0x20;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, freezeAck = 1u << 24;
            const uint synchronized = 1u << 18, idle = 1u << 7, transmit = 1u << 6, receive = 1u << 3;
            const uint activityMask = synchronized | idle | transmit | receive;
            can.Reset();
            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(address);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            Equal(0, bus.ReadDoubleWord(status) & activityMask, "Freeze exposes no synchronized bus activity");
            bus.WriteDoubleWord(address, frozen & ~halt);
            RunFor(22_000);
            Equal(synchronized | idle, bus.ReadDoubleWord(status) & activityMask, "An inactive synchronized bus reports IDLE");

            bus.WriteDoubleWord(mailbox + 4, 0x456u << 18);
            bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
            bus.WriteDoubleWord(mailbox, 0x0c010000);
            Equal(synchronized | idle, bus.ReadDoubleWord(status) & activityMask, "An armed mailbox leaves IDLE set before SOF");
            can.QueueReplayFrame("123#A5"); // The lower identifier wins arbitration.
            RunFor(12_000);
            Equal(synchronized | receive, bus.ReadDoubleWord(status) & activityMask, "A replay frame sets RX while the local transmitter waits");
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Waiting for bus access leaves TX pending");
            RunFor(120_000);
            Equal(synchronized | transmit, bus.ReadDoubleWord(status) & activityMask, "The local frame sets TX after the replay intermission");
            bus.WriteDoubleWord(address, frozen);
            Equal(synchronized | transmit, bus.ReadDoubleWord(status) & activityMask, "A Freeze request keeps the active transmission visible");
            RunFor(300_000);
            Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "Freeze waits for the active frame");
            Equal(0, bus.ReadDoubleWord(status) & activityMask, "Freeze clears the bus status tuple after intermission");
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The frame completed before the Freeze acknowledge");
            can.Reset();
        }

        private static void CheckExternalTransmitClockGate(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, freezeAck = 1u << 24, transmitting = 1u << 6;
            const ulong completion = 110_000; // Initial slot and 54 bits at 500 kbit/s.
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            var cases = new (ulong CutAt, ulong GateTime, bool RequestFreeze, bool Abort)[]
            {
                (10_000, 125_000, false, false),
                (98_000, 3_000, false, false),
                (10_000, 125_000, true, false),
                (10_000, 125_000, false, true),
            };
            foreach(var (cutAt, gateTime, requestFreeze, abort) in cases)
            {
                can.Reset();
                sent.Clear();
                can.SetHostAck(true);
                bus.WriteDoubleWord(clock, ClockEnable);
                bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
                var frozen = bus.ReadDoubleWord(address) | AbortEnable;
                bus.WriteDoubleWord(address + 4, 0x01320004);
                bus.WriteDoubleWord(address, frozen & ~halt);
                WaitForBusIntegration();
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox, 0x0c010077);
                RunFor(cutAt);
                Equal(transmitting, bus.ReadDoubleWord(address + 0x20) & transmitting, "IPC gates an active transmission");
                if(requestFreeze)
                {
                    bus.WriteDoubleWord(address, frozen);
                    Equal(0, bus.ReadDoubleWord(address) & freezeAck, "Freeze initially waits for the active frame");
                }
                if(abort)
                {
                    bus.WriteDoubleWord(mailbox, AbortCode);
                }
                bus.WriteDoubleWord(clock, 0);
                RunFor(gateTime);
                Equal(0, bus.ReadDoubleWord(flags) & 1, "clock loss cannot complete the frame or the mailbox");
                Equal(0x0c010077, bus.ReadDoubleWord(mailbox), "clock loss retains the armed TX mailbox and its timestamp");
                Equal(0, (uint)sent.Count, "clock loss cannot publish a frame");

                bus.WriteDoubleWord(clock, ClockEnable);
                if(abort)
                {
                    Equal(AbortCode, bus.ReadDoubleWord(mailbox) & (15u << 24), "a deferred abort completes when the clock returns");
                    Equal(1, bus.ReadDoubleWord(flags) & 1, "the abort signals its mailbox flag");
                    RunFor(completion);
                    Equal(0, (uint)sent.Count, "the aborted frame never retries");
                    continue;
                }
                if(requestFreeze)
                {
                    Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "the pending Freeze takes effect before retransmission");
                    RunFor(completion);
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "the mailbox remains armed in Freeze");
                    bus.WriteDoubleWord(address, frozen & ~halt);
                    WaitForBusIntegration();
                }
                RunFor(completion - 1);
                Equal(0, bus.ReadDoubleWord(flags) & 1, "the abandoned frame's old deadline cannot complete the retry");
                Equal(0, (uint)sent.Count, "the retry requires a complete frame from SOF");
                RunFor(1);
                Equal(1, bus.ReadDoubleWord(flags) & 1, "only the retry marks the mailbox complete");
                Equal(1, (uint)sent.Count, "the retained frame goes out once");
                Equal(0xa5, sent[0].Data[0], "the retry uses the original payload");
                RunFor(6_000);
            }
            can.FrameSent -= sent.Add;
            can.Reset();
        }

        private static void CheckTransmitWarning(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var control1 = address + 4;
            var status = address + 0x20;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, freezeAck = 1u << 24, warningEnable = 1u << 21;
            const uint warningMasks = 3u << 10, transmitWarning = 1u << 9, transmitWarningFlag = 1u << 17;
            const uint timing = 0x01320004; // 500 kbit/s.
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            can.SetHostAck(false);
            RunFor(6000);

            uint ReachWarningThreshold(bool enabled)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address) | (enabled ? warningEnable : 0);
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(control1, timing | warningMasks);
                Equal(enabled ? warningMasks : 0, bus.ReadDoubleWord(control1) & warningMasks, "WRNEN gates warning mask writes and readback");
                bus.WriteDoubleWord(address, frozen & ~halt);
                bus.WriteDoubleWord(address, (frozen & ~halt) ^ warningEnable);
                Equal(frozen & warningEnable, bus.ReadDoubleWord(address) & warningEnable, "WRNEN changes require Freeze mode");
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox, 0x0c010000);
                RunFor(2_000_000);
                Equal(transmitWarning, bus.ReadDoubleWord(status) & transmitWarning, "TXWRN reflects the elevated TEC independently of WRNEN");
                bus.WriteDoubleWord(address, frozen);
                RunFor(300_000);
                Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "Freeze drains the transmission attempt before WRNEN changes");
                return frozen;
            }

            var disabled = ReachWarningThreshold(enabled: false);
            Equal(0, bus.ReadDoubleWord(status) & transmitWarningFlag, "A threshold crossed with WRNEN clear does not latch TWRNINT");
            bus.WriteDoubleWord(address, disabled | warningEnable);
            Equal(0, bus.ReadDoubleWord(control1) & warningMasks, "Enabling WRNEN exposes the unchanged masks");
            bus.WriteDoubleWord(control1, timing | warningMasks);
            Equal(0, bus.ReadDoubleWord(status) & transmitWarningFlag, "Enabling WRNEN above the threshold does not latch a warning retroactively");
            Equal(0, can.ErrorWarning.IsSet ? 1u : 0u, "A disabled threshold crossing leaves the warning IRQ low");

            var enabled = ReachWarningThreshold(enabled: true);
            Equal(transmitWarningFlag, bus.ReadDoubleWord(status) & transmitWarningFlag, "An enabled threshold crossing latches TWRNINT");
            Equal(1, can.ErrorWarning.IsSet ? 1u : 0u, "TWRNINT with TWRNMSK raises the IRQ");
            bus.WriteDoubleWord(address, enabled & ~warningEnable);
            bus.WriteDoubleWord(control1, timing);
            Equal(0, bus.ReadDoubleWord(control1) & warningMasks, "Clearing WRNEN hides both warning masks");
            Equal(0, bus.ReadDoubleWord(status) & transmitWarningFlag, "Clearing WRNEN hides the latched warning");
            Equal(0, can.ErrorWarning.IsSet ? 1u : 0u, "Clearing WRNEN lowers the IRQ");
            bus.WriteDoubleWord(address, enabled);
            Equal(warningMasks, bus.ReadDoubleWord(control1) & warningMasks, "Disabled WRNEN blocked the mask write");
            Equal(transmitWarningFlag, bus.ReadDoubleWord(status) & transmitWarningFlag, "Re-enabling WRNEN exposes the pending warning");
            Equal(1, can.ErrorWarning.IsSet ? 1u : 0u, "Re-enabling WRNEN restores the pending IRQ");
            bus.WriteDoubleWord(status, transmitWarningFlag);
            Equal(0, bus.ReadDoubleWord(status) & transmitWarningFlag, "W1C clears the pending warning");
            Equal(0, can.ErrorWarning.IsSet ? 1u : 0u, "W1C lowers the warning IRQ");
            can.SetHostAck(true);
            can.Reset();
        }

        private static void CheckTransmitErrorCounterWrites(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var ecr = address + 0x1c;
            var status = address + 0x20;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, warningEnable = 1u << 21;
            const uint txWarningFlag = 1u << 17, txWarning = 1u << 9, faultMask = 3u << 4, passive = 1u << 4;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);

            void Configure(uint count)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address) | warningEnable;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x00320004); // 1 Mbit/s.
                bus.WriteDoubleWord(ecr, count);
                Equal(count, bus.ReadDoubleWord(ecr) & 0xff, "TXERRCNT accepts writes in Freeze");
                Equal(0, bus.ReadDoubleWord(status) & (txWarningFlag | txWarning), "Freeze holds TX warning status while TXERRCNT is programmed");
                bus.WriteDoubleWord(address, frozen & ~halt);
                bus.WriteDoubleWord(ecr, 0);
                Equal(count, bus.ReadDoubleWord(ecr) & 0xff, "TXERRCNT rejects writes in Normal mode");
            }

            void StartUnacknowledgedFrame()
            {
                WaitForBusIntegration(1_000);
                can.SetHostAck(false);
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mailbox, 0x0c010000);
                RunFor(48_000);
            }

            Configure(95);
            StartUnacknowledgedFrame();
            Equal(103, bus.ReadDoubleWord(ecr) & 0xff, "The first active transmit error increments the programmed counter by eight");
            Equal(txWarningFlag | txWarning, bus.ReadDoubleWord(status) & (txWarningFlag | txWarning), "The seeded counter crosses the warning threshold");
            can.SetHostAck(true);
            RunFor(120_000);

            Configure(128);
            RunFor(1000);
            Equal(passive | txWarningFlag | txWarning, bus.ReadDoubleWord(status) & (faultMask | txWarningFlag | txWarning),
                "Leaving Freeze publishes the programmed passive state and pending warning");
            StartUnacknowledgedFrame();
            Equal(128, bus.ReadDoubleWord(ecr) & 0xff, "The isolated error-passive transmitter preserves its programmed count on missing ACK");
            can.SetHostAck(true);
            RunFor(120_000);
            Equal(127, bus.ReadDoubleWord(ecr) & 0xff, "Successful retry decrements the programmed count");
            Equal(0, bus.ReadDoubleWord(status) & faultMask, "Counter below 128 returns the transmitter to Error Active");
            can.Reset();
        }

        private static void CheckReceiveErrorCounter(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var ecr = address + 0x1c;
            var status = address + 0x20;
            const uint halt = 1u << 28, warningEnable = 1u << 21, listenOnly = 1u << 3, rxMask = 1u << 10;
            const uint rxWarningFlag = 1u << 16, rxWarning = 1u << 8, faultMask = 3u << 4, passive = 1u << 4;
            const uint txCount = 7;
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);

            void Configure(uint rxCount, bool listen = false)
            {
                can.Reset();
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | warningEnable;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004 | rxMask | (listen ? listenOnly : 0));
                bus.WriteDoubleWord(address + Mailbox0, 0); // Only configured mailbox is inactive.
                var counts = (rxCount << 8) | txCount;
                bus.WriteDoubleWord(ecr, counts);
                Equal(counts, bus.ReadDoubleWord(ecr), "Freeze independently programs the transmit and receive counters");
                Equal(0, bus.ReadDoubleWord(status) & (rxWarning | rxWarningFlag), "Freeze keeps the prior RX warning state");
                bus.WriteDoubleWord(address, frozen & ~halt);
                bus.WriteDoubleWord(ecr, 0);
                Equal(counts, bus.ReadDoubleWord(ecr), "Normal mode protects both counters");
            }

            Configure(96);
            Equal(rxWarning | rxWarningFlag, bus.ReadDoubleWord(status) & (rxWarning | rxWarningFlag), "RXERRCNT=96 raises the independent receive warning");
            Equal(1, can.ErrorWarning.IsSet ? 1u : 0u, "RWRNINT and RWRNMSK assert the warning IRQ");
            WaitForBusIntegration();
            can.QueueReplayFrame("123#A5");
            RunFor(40_000);
            Equal(96u << 8 | txCount, bus.ReadDoubleWord(ecr), "The RX counter is unchanged before the ACK slot");
            RunFor(70_000);
            Equal(95u << 8 | txCount, bus.ReadDoubleWord(ecr), "A valid frame decrements only RXERRCNT even with no active mailbox");
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1), "Acceptance filtering drops the frame after protocol reception");
            Equal(rxWarningFlag, bus.ReadDoubleWord(status) & (rxWarning | rxWarningFlag), "RWRNINT stays latched after RXWRN clears");
            bus.WriteDoubleWord(status, rxWarningFlag);
            Equal(0, can.ErrorWarning.IsSet ? 1u : 0u, "Clearing RWRNINT lowers the warning IRQ");
            RunFor(6000);

            Configure(200);
            RunFor(2000);
            Equal(passive, bus.ReadDoubleWord(status) & faultMask, "The receive counter alone makes the controller Error Passive");
            can.OnFrameReceived(new CANMessageFrame(0x123, new byte[] { 0xa5 }));
            Equal(127u << 8 | txCount, bus.ReadDoubleWord(ecr), "An error-passive receiver returns below 128 after reception");
            Equal(0, bus.ReadDoubleWord(status) & faultMask, "A valid reception restores Error Active state");

            Configure(96, listen: true);
            RunFor(2000);
            can.OnFrameReceived(new CANMessageFrame(0x123, new byte[] { 0xa5 }));
            Equal(96u << 8 | txCount, bus.ReadDoubleWord(ecr), "Listen-Only freezes both counters during reception");
            Equal(passive, bus.ReadDoubleWord(status) & faultMask, "Listen-Only reports Error Passive independently of the counters");
            can.Reset();
        }

        private static void CheckErrorOverrun(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var port = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
            var address = instance.BaseAddress;
            var status = address + 0x20;
            var mailbox = address + Mailbox0;
            const uint errorInterrupt = 1u << 1, ackError = 1u << 13, overrun = 1u << 21;
            const uint errors = errorInterrupt | ackError | overrun;
            const uint halt = 1u << 28, errorMask = 1u << 14;
            const uint synchronized = 1u << 18, idle = 1u << 7, transmitting = 1u << 6;
            can.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            port.OnGPIO(instance.RxPin, true);
            var frozen = bus.ReadDoubleWord(address);
            bus.WriteDoubleWord(address + 4, 0x00320004 | errorMask); // 1 Mbit/s.
            bus.WriteDoubleWord(address, frozen & ~halt);
            RunFor(12_000);
            Equal(synchronized | idle, bus.ReadDoubleWord(status) & (synchronized | idle),
                $"the recessive RX pad lets CAN synchronize before the first attempt (MCR={bus.ReadDoubleWord(address):x}, CTRL1={bus.ReadDoubleWord(address + 4):x})");
            can.SetHostAck(false);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
            bus.WriteDoubleWord(mailbox, 0x0c010000);

            RunFor(2_000);
            Equal(transmitting, bus.ReadDoubleWord(status) & transmitting, "the first attempt starts after the socket arbitration slot");
            RunFor(46_000);
            Equal(8, bus.ReadDoubleWord(address + 0x1c) & 0xff, "First unacknowledged attempt increments TEC");
            Equal(errorInterrupt | ackError, bus.ReadDoubleWord(status) & errors, "A single error does not set ERROVR");
            RunFor(63_000);
            Equal(errorInterrupt | ackError, bus.ReadDoubleWord(status) & errors, "Reading the detail prevents overrun on the next error");

            RunFor(126_000);
            Equal(32, bus.ReadDoubleWord(address + 0x1c) & 0xff, "Two subsequent attempts fail without reading ESR1");
            Equal(errors, bus.ReadDoubleWord(status) & errors, "Two unread errors accumulate and set ERROVR");
            bus.WriteDoubleWord(status, 0);
            Equal(errorInterrupt | overrun, bus.ReadDoubleWord(status) & errors, "Reading details and writing zero leave ERROVR set");
            bus.WriteDoubleWord(status, errorInterrupt);
            Equal(overrun, bus.ReadDoubleWord(status) & errors, "Clearing ERRINT leaves ERROVR independently pending");
            Equal(0, can.BusError.IsSet ? 1u : 0u, "ERROVR does not raise a standalone IRQ");
            bus.WriteDoubleWord(status, overrun);
            Equal(0, bus.ReadDoubleWord(status) & errors, "Writing one clears ERROVR");

            can.SetHostAck(true);
            RunFor(120_000);
            can.Reset();
        }

        private static void CheckLocalTransmitArbitration(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, lprioEnable = 1u << 13, lowestBuffer = 1u << 4;
            const uint disableSelfReception = 1u << 17;
            const uint txInactive = 8u << 24, txData = 12u << 24, oneByte = 1u << 16;
            const uint extended = (1u << 22) | (1u << 21), remote = 1u << 20;
            var frames = new (uint Id, uint Priority, bool Extended, bool Remote, byte Data)[]
            {
                (0x600, 0, false, false, 0x90),
                (0x321, 3, false, false, 0x11),
                ((0x123u << 18) | 0x12, 3, true, false, 0x22),
                (0x123, 3, false, true, 0),
                (0x123, 3, false, false, 0x44),
                (0x123, 3, false, false, 0x55),
                (0x122, 7, false, false, 0x66),
                (0x700, 0, false, false, 0xa5),
            };
            var sent = new List<CANMessageFrame>();

            void Arm(uint index)
            {
                var frame = frames[index];
                var mb = mailbox + index * MailboxStride;
                var identifier = frame.Extended ? frame.Id : frame.Id << 18;
                bus.WriteDoubleWord(mb + 4, identifier | (frame.Priority << 29));
                bus.WriteDoubleWord(mb + 8, (uint)frame.Data << 24);
                bus.WriteDoubleWord(mb, txData | oneByte | (frame.Extended ? extended : 0) | (frame.Remote ? remote : 0));
            }

            void CheckOrder(string scenario, bool lbuf, bool lprio, bool firstAlreadyStarted, params int[] expected)
            {
                can.Reset();
                sent.Clear();
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | 7u | disableSelfReception | (lprio ? lprioEnable : 0);
                var timing = 0x01320004 | (lbuf ? lowestBuffer : 0);
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, timing);
                for(var i = 0u; i < frames.Length; i++)
                {
                    bus.WriteDoubleWord(mailbox + i * MailboxStride, txInactive);
                }
                bus.WriteDoubleWord(address, frozen & ~halt);
                bus.WriteDoubleWord(address, (frozen & ~halt) ^ lprioEnable);
                bus.WriteDoubleWord(address + 4, timing ^ lowestBuffer);
                Equal(frozen & lprioEnable, bus.ReadDoubleWord(address) & lprioEnable, $"{scenario} LPRIOEN is protected outside Freeze");
                Equal(timing & lowestBuffer, bus.ReadDoubleWord(address + 4) & lowestBuffer, $"{scenario} LBUF is protected outside Freeze");
                WaitForBusIntegration();

                Arm(7);
                if(firstAlreadyStarted)
                {
                    RunFor(20_000);
                    Equal(0, bus.ReadDoubleWord(flags) & 0xff, $"{scenario} first frame is still in flight");
                }
                foreach(var index in new uint[] { 5, 3, 1, 6, 2, 4, 0 })
                {
                    Arm(index);
                }
                RunFor(1_500_000);

                Equal(0xff, bus.ReadDoubleWord(flags) & 0xff, $"{scenario} all programmed mailboxes complete");
                Equal((uint)expected.Length, (uint)sent.Count, $"{scenario} sends each frame once");
                for(var i = 0; i < expected.Length; i++)
                {
                    var reference = frames[expected[i]];
                    var wire = sent[i];
                    var description = $"{scenario} frame {i + 1} from MB{expected[i]}";
                    Equal(reference.Id, wire.Id, $"{description} ID");
                    Equal(reference.Extended ? 1u : 0, wire.ExtendedFormat ? 1u : 0, $"{description} IDE");
                    Equal(reference.Remote ? 1u : 0, wire.RemoteFrame ? 1u : 0, $"{description} RTR");
                    if(!reference.Remote)
                    {
                        Equal(1, (uint)wire.Data.Length, $"{description} payload length");
                        Equal(reference.Data, wire.Data[0], $"{description} payload");
                    }
                }
            }

            RunFor(6_000);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            can.FrameSent += sent.Add;
            try
            {
                CheckOrder("CAN arbitration fields", false, false, true, 7, 6, 4, 5, 3, 2, 1, 0);
                CheckOrder("LBUF overrides LPRIOEN", true, true, true, 7, 0, 1, 2, 3, 4, 5, 6);
                CheckOrder("Local priority then CAN arbitration fields", false, true, true, 7, 0, 4, 5, 3, 2, 1, 6);
                CheckOrder("An idle controller reselects before SOF", false, false, false, 6, 4, 5, 3, 2, 1, 0, 7);

                sent.Clear();
                bus.WriteDoubleWord(flags, 0xff);
                Arm(7);
                bus.WriteDoubleWord(mailbox + 7 * MailboxStride, txInactive);
                RunFor(200_000);
                Equal(0, (uint)sent.Count, "Deactivating the selected mailbox before SOF withdraws it from arbitration");
                Equal(0, bus.ReadDoubleWord(flags) & 0xff, "The withdrawn mailbox has no completion flag");
                Arm(6);
                RunFor(200_000);
                Equal(1u << 6, bus.ReadDoubleWord(flags) & 0xff, "The next mailbox can start after withdrawal");
            }
            finally
            {
                can.FrameSent -= sent.Add;
            }
        }

        private static void CheckTransmitPriorityStatus(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var flags = address + InterruptFlag1;
            var esr2 = address + 0x38;
            const uint halt = 1u << 28, lprioEnable = 1u << 13, lowestBuffer = 1u << 4;
            const uint disableSelfReception = 1u << 17, txAbortEnable = 1u << 12;
            const uint inactive = 1u << 13, valid = 1u << 14, rxEmpty = 4u << 24, txInactive = 8u << 24;
            const uint txOneByte = 0x0c010000, codeMask = 0xfu << 24;
            const uint arbitrationDelay = 5u << 19, arbitrationDelayMask = 31u << 19;

            ulong Mailbox(uint index) => address + Mailbox0 + index * MailboxStride;

            uint Configure(uint mcrOptions = 0, uint ctrlOptions = 0)
            {
                can.Reset();
                Equal(0, bus.ReadDoubleWord(esr2), "Reset clears ESR2");
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | 3u | disableSelfReception | mcrOptions;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004 | ctrlOptions);
                for(var i = 0u; i < 4; i++)
                {
                    bus.WriteDoubleWord(Mailbox(i), rxEmpty);
                }
                return frozen & ~halt;
            }

            void Arm(uint index, uint id, uint priority = 0)
            {
                var mb = Mailbox(index);
                bus.WriteDoubleWord(mb + 4, id << 18 | priority << 29);
                bus.WriteDoubleWord(mb + 8, 0xa5000000);
                bus.WriteDoubleWord(mb, txOneByte);
            }

            void CheckStatus(uint expected, string description)
                => Equal(expected, bus.ReadDoubleWord(esr2), description);

            void CheckWorst(uint expectedMailbox, uint mcrOptions, uint ctrlOptions, string description)
            {
                var running = Configure(mcrOptions, ctrlOptions);
                bus.WriteDoubleWord(address, running);
                WaitForBusIntegration();
                Arm(0, 0x111, priority: 7);
                Arm(1, 0x700, priority: 3);
                Arm(2, 0x012);
                Arm(3, 0x111);
                RunFor(20_000);
                CheckStatus(valid | expectedMailbox << 16, description);
                RunFor(600_000);
            }

            RunFor(6_000);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            can.SetHostAck(true);

            CheckWorst(1, 0, 0, "Without an inactive MB, ESR2 reports the worst pending CAN identifier");
            CheckWorst(3, lprioEnable, lowestBuffer, "LBUF reports the highest numbered pending TX mailbox");
            CheckWorst(0, lprioEnable, 0, "LPRIOEN reports the worst pending local priority");

            var normal = Configure(txAbortEnable);
            bus.WriteDoubleWord(Mailbox(1), txInactive);
            bus.WriteDoubleWord(Mailbox(2), 0);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) & ~arbitrationDelayMask | arbitrationDelay);
            bus.WriteDoubleWord(address, normal);
            WaitForBusIntegration();
            Arm(0, 0x123);
            RunFor(20_000);
            CheckStatus(valid | inactive | 1u << 16, "ESR2 chooses the lowest inactive mailbox of either inactive CODE");
            bus.WriteDoubleWord(esr2, uint.MaxValue);
            CheckStatus(valid | inactive | 1u << 16, "ESR2 status fields are read-only");
            bus.WriteDoubleWord(Mailbox(0), AbortCode);
            CheckStatus(valid | inactive | 1u << 16, "A pending abort write to the transmitting mailbox preserves VPS");
            bus.WriteDoubleWord(Mailbox(1), rxEmpty);
            Equal(0, bus.ReadDoubleWord(esr2) & valid, "An accepted mailbox C/S write invalidates VPS");
            // The CRC begins after 28 stuffed bits. TASD adds five bits to the scan start.
            RunFor(47_999);
            Equal(0, bus.ReadDoubleWord(esr2) & valid, "VPS remains invalid until the configured CRC-based arbitration point");
            RunFor(1);
            CheckStatus(valid | inactive | 2u << 16, "The TASD scan reports the new lowest inactive mailbox");
            RunFor(72_000);

            normal = Configure(txAbortEnable);
            bus.WriteDoubleWord(address, normal);
            WaitForBusIntegration();
            Arm(1, 0x123);
            RunFor(109_999);
            Equal(0, bus.ReadDoubleWord(flags) & 2, "The only TX mailbox is still transmitting");
            Equal(0, bus.ReadDoubleWord(esr2) & valid, "The sole active transmitter is excluded from LPTM");
            RunFor(1);
            Equal(2, bus.ReadDoubleWord(flags) & 2, "The sole TX completes at EOF");
            CheckStatus(valid | inactive | 1u << 16, "Successful TX publishes its own mailbox when no inactive MB was available");
            bus.WriteDoubleWord(Mailbox(1), rxEmpty);
            Equal(txInactive, bus.ReadDoubleWord(Mailbox(1)) & codeMask, "AEN blocks TX C/S writes while IFLAG is set");
            CheckStatus(valid | inactive | 1u << 16, "An IFLAG-blocked C/S write preserves VPS");
            bus.WriteDoubleWord(flags, 2);
            bus.WriteDoubleWord(Mailbox(1), rxEmpty);
            Equal(rxEmpty, bus.ReadDoubleWord(Mailbox(1)) & codeMask, "Clearing IFLAG permits the C/S write");
            Equal(0, bus.ReadDoubleWord(esr2) & valid, "The unblocked C/S write invalidates VPS");
            RunFor(6_000);

            normal = Configure();
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) & ~arbitrationDelayMask | arbitrationDelay);
            bus.WriteDoubleWord(address, normal);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#A5");
            RunFor(20_000);
            bus.WriteDoubleWord(Mailbox(2), txInactive);
            RunFor(47_999);
            Equal(0, bus.ReadDoubleWord(esr2) & valid, "A received frame also waits for its CRC-based arbitration point");
            RunFor(1);
            CheckStatus(valid | inactive | 2u << 16, "The receive frame's TASD scan publishes ESR2");
            RunFor(72_000);
        }

        private static void CheckClassicFrameVariants(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, disableSelfReception = 1u << 17;
            const uint extendedId = 0x048e3456, standardId = 0x123;
            RunFor(6000); // Let the previous test's final intermission finish.
            can.Reset();
            var frozen = bus.ReadDoubleWord(address + ModuleConfiguration) | disableSelfReception;
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // FXOSC, 500 kbit/s.
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
            WaitForBusIntegration();

            CANMessageFrame outgoing = null;
            var transmitted = 0u;
            can.FrameSent += frame =>
            {
                outgoing = frame;
                transmitted++;
            };
            // Independent stuffed lengths through EOF: extended data 75, extended RTR 66,
            // standard data 54 and standard RTR 45. The first arbitration window is 2 µs.
            var cases = new (uint Id, bool Extended, bool Remote, string Replay, ulong Completion)[]
            {
                (extendedId, true, false, null, 152000),
                (extendedId, true, true, null, 134000),
                (standardId, false, true, "123#R8", 92000),
                (standardId, false, true, "048E3456#R8", 92000),
                (standardId, false, true, "123#A5", 206000),
                (extendedId, true, false, "123#R8", 248000),
                (0x00040000, true, false, "7FF#A5", 158000),
            };
            foreach(var test in cases)
            {
                var description = $"CAN 0x{test.Id:x} {(test.Remote ? "RTR" : "data")} against {test.Replay ?? "idle bus"}";
                var prior = transmitted;
                var dlc = test.Remote ? 8u : 1u;
                var layout = (test.Extended ? 1u << 21 : 0) | (test.Remote ? 1u << 20 : 0);
                bus.WriteDoubleWord(address + InterruptFlag1, 1);
                bus.WriteDoubleWord(mailbox + 4, test.Extended ? test.Id : test.Id << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5102030);
                bus.WriteDoubleWord(mailbox, (0xcu << 24) | layout | (dlc << 16));
                if(test.Replay != null)
                {
                    can.QueueReplayFrame(test.Replay);
                }
                RunFor(test.Completion - 1);
                Equal(prior, transmitted, $"{description} pending just before EOF");
                RunFor(1);
                Equal(prior + 1, transmitted, $"{description} completes on the expected bit");
                Equal(test.Id, outgoing.Id, $"{description} ID");
                Equal(test.Extended ? 1u : 0u, outgoing.ExtendedFormat ? 1u : 0u, $"{description} IDE");
                Equal(test.Remote ? 1u : 0u, outgoing.RemoteFrame ? 1u : 0u, $"{description} RTR");
                Equal(dlc, (uint)outgoing.Data.Length, $"{description} DLC");
                Equal(test.Remote ? 4u : 8u, (bus.ReadDoubleWord(mailbox) >> 24) & 15, $"{description} mailbox code after TX");
                Equal(0, bus.ReadDoubleWord(address + 0x1c) & 0xff, $"{description} no transmit error");
                RunFor(200000); // Finish intermission and any replay frame that lost arbitration.
            }
        }

        private static void CheckClassicReplay(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var fifo = address + Mailbox0;
            const uint fifoEnable = 1u << 29, halt = 1u << 28, framesAvailable = 1u << 5;
            const uint extendedId = 0x048e3456, standardId = 0x123;
            can.Reset();
            var frozen = bus.ReadDoubleWord(address + ModuleConfiguration) | fifoEnable;
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // FXOSC at 16 MHz, 500 kbit/s.
            bus.WriteDoubleWord(address + LegacyFilter0, (1u << 30) | (extendedId << 1));
            bus.WriteDoubleWord(address + LegacyFilter0 + 4, (1u << 31) | (standardId << 19));
            bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
            WaitForBusIntegration();

            bus.WriteDoubleWord(address + 8, 0x1234);
            can.QueueReplayFrame("048E3456#A5");
            RunFor(153999);
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "extended replay waits for the second bit of intermission");
            RunFor(1);
            Equal(framesAvailable, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "extended replay reaches FIFO");
            Equal(0x210000, bus.ReadDoubleWord(fifo) & 0x3f0000, "FIFO retains extended IDE and DLC");
            Equal(0x1237, bus.ReadDoubleWord(fifo) & 0xffff, "Legacy FIFO retains the extended frame's header timestamp");
            Equal(extendedId, bus.ReadDoubleWord(fifo + 4), "FIFO retains full extended ID");
            Equal(0xa5, bus.ReadDoubleWord(fifo + 8) >> 24, "FIFO receives extended payload");
            bus.ReadDoubleWord(fifo + 12);
            bus.WriteDoubleWord(address + InterruptFlag1, framesAvailable);
            RunFor(4000); // Complete the two remaining intermission bits.

            can.QueueReplayFrame("123#R8");
            RunFor(92000);
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "remote replay reaches EOF before publishing to the FIFO");
            RunFor(1999);
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "remote replay is pending before the second intermission bit");
            RunFor(1);
            Equal(framesAvailable, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "remote replay reaches FIFO at the second intermission bit");
            Equal(0x180000, bus.ReadDoubleWord(fifo) & 0x3f0000, "FIFO retains RTR and requested DLC");
            Equal(standardId << 18, bus.ReadDoubleWord(fifo + 4), "FIFO retains standard remote ID");
            bus.ReadDoubleWord(fifo + 12);
            bus.WriteDoubleWord(address + InterruptFlag1, framesAvailable);
            RunFor(4000);

            can.QueueReplayFrame("123#R8_F");
            RunFor(92000);
            Equal(framesAvailable, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "raw remote DLC reaches Legacy FIFO");
            Equal(0x1f0000, bus.ReadDoubleWord(fifo) & 0x3f0000, "Legacy FIFO preserves RTR and the raw DLC 15");
            bus.ReadDoubleWord(fifo + 12);
            bus.WriteDoubleWord(address + InterruptFlag1, framesAvailable);
            RunFor(4000);

            bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
            bus.WriteDoubleWord(address + 4, 0x00320004); // Guest runs at 1 Mbit/s, socket remains at 500 kbit/s.
            bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#R8");
            RunFor(100000);
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & framesAvailable, "incompatible replay clock is ignored");
        }

        private static void CheckRemoteRequestHandling(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can3"];
            var instance = Instances[3];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var flags = address + InterruptFlag1;
            var rx = address + Mailbox0 + 8 * MailboxStride;
            var answer = rx + MailboxStride;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, storing = 1u << 17;
            const uint noSelfReception = 1u << 17;
            const uint empty = 4u << 24, rAnswer = 10u << 24, tAnswer = 14u << 24, codeMask = 15u << 24;
            const uint rxFlag = 1u << 8, answerFlag = 1u << 9, remote = 1u << 20, replyLength = 1u << 16;
            const uint id = 0x123, sentinel = 0x11223344;
            var transmitted = new List<CANMessageFrame>();

            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);

            void Configure(bool storeRequests = false, bool enableFifo = false, bool enableSelfReception = false)
            {
                can.Reset();
                var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | 9;
                frozen |= (enableFifo ? fifoEnable : 0) | (enableSelfReception ? 0 : noSelfReception);
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
                bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | (storeRequests ? storing : 0));
                bus.WriteDoubleWord(address + 0x10, 0); // The RX global mask accepts every ID.
                if(enableFifo)
                {
                    bus.WriteDoubleWord(address + LegacyFilter0, (1u << 31) | (id << 19));
                    bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
                }
                bus.WriteDoubleWord(rx + 4, id << 18);
                bus.WriteDoubleWord(rx + 8, sentinel);
                bus.WriteDoubleWord(rx, empty);
                bus.WriteDoubleWord(answer + 4, id << 18);
                bus.WriteDoubleWord(answer + 8, 0xa5000000);
                bus.WriteDoubleWord(answer, rAnswer | replyLength);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
                transmitted.Clear();
            }

            can.FrameSent += transmitted.Add;
            try
            {
                Configure();
                can.QueueReplayFrame("124#R8");
                can.QueueReplayFrame("048C0000#R8");
                RunFor(300000);
                Equal(0, bus.ReadDoubleWord(flags) & (rxFlag | answerFlag), "RRS=0 ignores RTR without exact ID and format");
                Equal(0, (uint)transmitted.Count, "RANSWER ignores the RX global mask");
                bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | storing);
                Equal(0, bus.ReadDoubleWord(ctrl2) & storing, "CTRL2.RRS is protected outside Freeze");

                can.QueueReplayFrame("123#R8");
                RunFor(92000);
                Equal(tAnswer, bus.ReadDoubleWord(answer) & codeMask, "An exact RTR match arms TANSWER at EOF");
                Equal(0, bus.ReadDoubleWord(flags) & (rxFlag | answerFlag), "Mailbox IFLAG waits for the answer transmission");
                RunFor(200000);
                Equal(answerFlag, bus.ReadDoubleWord(flags) & (rxFlag | answerFlag), "RRS=0 completes TX without storing the request");
                Equal(rAnswer, bus.ReadDoubleWord(answer) & codeMask, "The successful answer rearms RANSWER");
                Equal(1, (uint)transmitted.Count, "The automatic response transmits one frame");
                Equal(id, transmitted[0].Id, "The answer preserves the configured ID");
                Equal(1, (uint)transmitted[0].Data.Length, "The answer uses its own DLC");
                Equal(0xa5, transmitted[0].Data[0], "The answer uses its own payload");

                Configure(enableSelfReception: true);
                bus.WriteDoubleWord(answer, rAnswer | remote | replyLength);
                can.QueueReplayFrame("123#R8");
                RunFor(400000);
                Equal(1, (uint)transmitted.Count, "An automatic RTR answer sends once with self reception enabled");
                Equal(1, transmitted[0].RemoteFrame ? 1u : 0u, "RANSWER retains its configured RTR bit");
                Equal(rAnswer, bus.ReadDoubleWord(answer) & codeMask, "The RTR answer also rearms RANSWER");

                Configure(storeRequests: true);
                can.QueueReplayFrame("123#R8_F");
                RunFor(90000);
                Equal(rxFlag, bus.ReadDoubleWord(flags) & (rxFlag | answerFlag), "RRS=1 stores RTR in the normal RX mailbox at EOF");
                Equal(0x021f0000, bus.ReadDoubleWord(rx) & 0x0fff0000, "Stored RTR preserves the raw DLC");
                Equal(sentinel, bus.ReadDoubleWord(rx + 8), "The remote request leaves mailbox payload bytes intact");
                Equal(0, (uint)transmitted.Count, "RRS=1 suppresses automatic response");
                RunFor(6000);

                Configure(enableFifo: true);
                for(var i = 0; i < 7; i++)
                {
                    can.QueueReplayFrame("123#R8");
                }
                RunFor(1000000);
                Equal(0xe0, bus.ReadDoubleWord(flags) & (0xe0 | rxFlag | answerFlag), "Legacy FIFO matching and overflow take precedence over RANSWER");
                Equal(0x00180000, bus.ReadDoubleWord(address + Mailbox0) & 0x003f0000, "The FIFO stores the remote request");
                Equal(0, (uint)transmitted.Count, "A matching FIFO remote request never triggers RANSWER");
            }
            finally
            {
                can.FrameSent -= transmitted.Add;
            }
        }

        private static void CheckMailboxRAMBanks(IMachine machine, IBusController bus)
        {
            const ulong bankSize = 0x200;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12;
            const uint region0Payload64 = 3u << 16, region1Payload16 = 1u << 19;
            const uint lastWordPattern = 0x01234567;

            for(var number = 0; number < Instances.Length; number++)
            {
                var instance = Instances[number];
                bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
                var limit = instance.BaseAddress + Mailbox0 + 2 * bankSize;
                var lastWord = limit - sizeof(uint);
                var before = bus.ReadDoubleWord(lastWord);
                bus.WriteDoubleWord(lastWord, lastWordPattern);
                Equal(lastWordPattern, bus.ReadDoubleWord(lastWord), $"CAN{number} exposes the last word of RAM bank 1");
                bus.WriteDoubleWord(lastWord, before);
                bus.WriteDoubleWord(limit, lastWordPattern);
                Equal(0, bus.ReadDoubleWord(limit), $"CAN{number} has no mailbox RAM at the start of bank 2");
            }

            // The 32-mailbox controller can use bank 1 once large payloads fill bank 0 with seven mailboxes.
            var can = (YuntuFlexCAN)machine["sysbus.can3"];
            var smallController = Instances[3];
            var address = smallController.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var mailbox = address + Mailbox0 + bankSize;
            const uint mailboxIndex = 7, id = 0x123;
            CANMessageFrame transmitted = null;
            void Capture(CANMessageFrame frame) => transmitted = frame;
            can.Reset();
            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * smallController.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(smallController.RxMuxRegister + 4, (uint)smallController.RxMuxFunction << 8);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fdEnable | mailboxIndex;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | iso);
            bus.WriteDoubleWord(address + 0xc00, region0Payload64 | region1Payload16);
            bus.WriteDoubleWord(mcr, frozen & ~halt);

            can.FrameSent += Capture;
            try
            {
                bus.WriteDoubleWord(mailbox + 4, id << 18);
                bus.WriteDoubleWord(mailbox + 8, 0x01020304);
                bus.WriteDoubleWord(mailbox + 12, 0x05060708);
                bus.WriteDoubleWord(mailbox + 16, 0x090a0b0c);
                bus.WriteDoubleWord(mailbox, 0x8c090000); // Transmit a 12-byte FD frame.
                RunFor(400000);
                Equal(1u << (int)mailboxIndex, bus.ReadDoubleWord(address + InterruptFlag1), "Bank 1 CAN3 TX signals MB7");
                Equal(id, transmitted?.Id ?? uint.MaxValue, "Bank 1 CAN3 TX sends the programmed identifier");
                Equal(12, (uint)transmitted.Data.Length, "Bank 1 CAN3 TX sends 12 bytes");
                Equal(0x0c, transmitted.Data[11], "Bank 1 CAN3 TX uses the region's 16-byte payload capacity");
            }
            finally
            {
                can.FrameSent -= Capture;
            }
        }

        private static void CheckLegacyFifoFDCompatibility(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var ctrl2 = address + 0x34;
            const uint halt = 1u << 28, legacyFifoEnable = 1u << 29, fdEnable = 1u << 11;
            const uint enhancedFifoEnable = 1u << 31, iso = 1u << 12, framesAvailable = 1u << 5;
            const uint id = 0x123, rxEmpty = 4u << 24, receiveCodeMask = 15u << 24;
            can.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);

            var frozen = bus.ReadDoubleWord(mcr);
            var legacy = frozen | legacyFifoEnable;
            bus.WriteDoubleWord(mcr, legacy);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + LegacyFilter0, id << 19);
            bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
            bus.WriteDoubleWord(mcr, legacy & ~halt);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#A5");
            RunFor(200000);
            Equal(framesAvailable, bus.ReadDoubleWord(flags) & framesAvailable, "Classical CAN fills the Legacy FIFO");

            bus.WriteDoubleWord(mcr, legacy);
            bus.WriteDoubleWord(mcr, legacy | fdEnable);
            Equal(fdEnable, bus.ReadDoubleWord(mcr) & (fdEnable | legacyFifoEnable), "CAN FD and Legacy FIFO cannot be enabled together");
            Equal(0, bus.ReadDoubleWord(flags) & framesAvailable, "Leaving Legacy FIFO clears its frame flag");
            bus.WriteDoubleWord(mcr, legacy | fdEnable);
            Equal(fdEnable, bus.ReadDoubleWord(mcr) & (fdEnable | legacyFifoEnable), "CAN FD blocks a later Legacy FIFO enable");

            bus.WriteDoubleWord(address + EnhancedFifoControl, enhancedFifoEnable);
            Equal(enhancedFifoEnable, bus.ReadDoubleWord(address + EnhancedFifoControl), "CAN FD allows the Enhanced FIFO");
            bus.WriteDoubleWord(address + EnhancedFifoControl, 0);
            bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | iso);
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(mcr, (legacy | fdEnable) & ~halt);
            WaitForBusIntegration();
            can.QueueReplayFrame("123##4B6");
            RunFor(200000);
            Equal(1, bus.ReadDoubleWord(flags) & 1u, "FD RX uses MB0 after the rejected Legacy FIFO enable");
            Equal(2u << 24, bus.ReadDoubleWord(mailbox) & receiveCodeMask, "FD RX leaves MB0 full");
            Equal(0xb6, bus.ReadDoubleWord(mailbox + 8) >> 24, "FD RX stores its payload in MB0");

            bus.WriteDoubleWord(mcr, frozen | fdEnable);
            bus.WriteDoubleWord(mcr, legacy);
            Equal(legacyFifoEnable, bus.ReadDoubleWord(mcr) & (fdEnable | legacyFifoEnable), "Clearing FDEN permits Legacy FIFO configuration again");
        }

        private static void CheckFDTransceiverDelay(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var etdc = address + 0xbfc;
            var fdctrl = address + 0xc00;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12, bte = 1u << 13;
            const uint rateSwitch = 1u << 31, measurementDisable = 1u << 30;
            const uint legacyEnable = 1u << 15, legacyOffset = 3u << 8;
            const uint enhancedEnable = 1u << 31, enhancedOffset = 5u << 16;
            const uint enhancedConfig = enhancedEnable | enhancedOffset | measurementDisable;
            const uint legacyFail = 1u << 14, enhancedFail = 1u << 15;
            const uint fdTransmit = 0x8c010000, brs = 1u << 30;
            const uint initialMeasurement = 0x1b;

            can.Reset();
            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fdEnable;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 2 Mbit/s data.
            var control = bus.ReadDoubleWord(ctrl2) | iso;
            bus.WriteDoubleWord(ctrl2, control);
            bus.WriteDoubleWord(fdctrl, rateSwitch | legacyEnable | legacyOffset | legacyFail | 0x3f);
            Equal(rateSwitch | legacyEnable | legacyOffset, bus.ReadDoubleWord(fdctrl), "FDCTRL TDCFAIL and TDCVAL cannot be set by software");
            bus.WriteDoubleWord(etdc, enhancedConfig);
            Equal(0, bus.ReadDoubleWord(etdc), "ETDC is inactive with BTE clear");

            bus.WriteDoubleWord(ctrl2, control | bte);
            Equal(1u << 16, bus.ReadDoubleWord(etdc), "ETDC exposes its reset offset when BTE is enabled");
            bus.WriteDoubleWord(etdc, enhancedConfig | enhancedFail | initialMeasurement);
            Equal(enhancedConfig | initialMeasurement, bus.ReadDoubleWord(etdc), "ETDC accepts configuration and software value, with ETDCFAIL W1C");
            bus.WriteDoubleWord(address + 0xbf0, 1); // Nominal prescaler 2; data prescaler 1.
            bus.WriteDoubleWord(address + 0xbf4, 0x0040300a); // 16 nominal time quanta.
            bus.WriteDoubleWord(address + 0xbf8, 0x00401004); // 8 data time quanta.
            bus.WriteDoubleWord(mailbox, 0);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            bus.WriteDoubleWord(etdc, measurementDisable | (2u << 16) | initialMeasurement);
            Equal(enhancedConfig | initialMeasurement, bus.ReadDoubleWord(etdc), "Normal mode preserves ETDC enable and offset");

            bus.WriteDoubleWord(mailbox, fdTransmit);
            RunFor(200000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The unswitched FD frame completes");
            Equal(enhancedConfig | initialMeasurement, bus.ReadDoubleWord(etdc), "FD without BRS leaves the compensation value unchanged");
            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, fdTransmit | brs);
            RunFor(31999);
            Equal(enhancedConfig | initialMeasurement, bus.ReadDoubleWord(etdc), "ETDCVAL is unchanged just before the FDF-to-res edge");
            RunFor(1);
            Equal(enhancedConfig | 5, bus.ReadDoubleWord(etdc), "Offset-only ETDC captures five PE cycles at the res bit");
            RunFor(200000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The enhanced timing test frame completes");

            bus.WriteDoubleWord(mcr, frozen);
            CompleteSoftwareReset(bus, mcr, frozen);
            Equal(measurementDisable, bus.ReadDoubleWord(etdc) & (measurementDisable | 0xff), "SOFTRST retains TDMDIS and clears ETDCVAL");
            bus.WriteDoubleWord(ctrl2, control);
            Equal(0, bus.ReadDoubleWord(etdc), "Clearing BTE hides ETDC again");
            Equal(rateSwitch | legacyOffset | legacyEnable, bus.ReadDoubleWord(fdctrl), "Clearing BTE restores legacy delay configuration");
            bus.WriteDoubleWord(mailbox, 0);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();
            bus.WriteDoubleWord(mailbox, fdTransmit | brs);
            RunFor(32000);
            Equal(3, bus.ReadDoubleWord(fdctrl) & 0x3f, "The virtual line's zero propagation delay leaves the legacy offset as TDCVAL");
            RunFor(200000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The legacy timing test frame completes");
        }

        private static void CheckListenOnlyReception(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            const uint halt = 1u << 28, listenOnly = 1u << 3, errorMask = 1u << 14;
            const uint bit0Error = 1u << 14, errorInterrupt = 1u << 1, receiveCodeMask = 15u << 24;
            const uint counters = 0x3121, rxEmpty = 4u << 24;
            can.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = bus.ReadDoubleWord(mcr) & ~0x7fu;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004 | listenOnly | errorMask); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(ecr, counters);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(mcr, frozen & ~halt);

            can.SetHostAck(false);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#A5");
            RunFor(93999); // 54 stuffed bits through EOF, including eight bits after the ACK slot.
            Equal(0, bus.ReadDoubleWord(esr) & (bit0Error | errorInterrupt), "Listen-only waits through the ACK slot");
            RunFor(1);
            Equal(bit0Error | errorInterrupt, bus.ReadDoubleWord(esr) & (bit0Error | errorInterrupt), "Missing peer ACK raises BIT0ERR and ERRINT");
            Equal(1, can.BusError.IsSet ? 1u : 0u, "ERRMSK routes the listen-only bit error to the error IRQ");
            Equal(errorInterrupt, bus.ReadDoubleWord(esr) & (bit0Error | errorInterrupt), "Reading ESR1 clears BIT0ERR while ERRINT remains pending");
            bus.WriteDoubleWord(esr, errorInterrupt);
            Equal(0, can.BusError.IsSet ? 1u : 0u, "ERRINT acknowledgement releases the error IRQ");
            RunFor(200000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Listen-only drops a frame without peer acknowledgement");
            Equal(rxEmpty, bus.ReadDoubleWord(mailbox) & receiveCodeMask, "Unacknowledged replay leaves the mailbox empty");
            bus.ReadDoubleWord(address + 8); // Release the mailbox after reading C/S.
            Equal(counters, bus.ReadDoubleWord(ecr), "Listen-only leaves both error counters frozen on failure");

            can.QueueReplayFrame("123#5A");
            RunFor(60000);
            can.SetHostAck(true);
            RunFor(200000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "A peer ACK permits normal listen-only delivery");
            Equal(0x5a, bus.ReadDoubleWord(mailbox + 8) >> 24, "Listen-only delivers the acknowledged payload");
            Equal(counters, bus.ReadDoubleWord(ecr), "Listen-only leaves both error counters frozen on success");

            const uint fdEnable = 1u << 11, iso = 1u << 12;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(mcr, frozen | fdEnable);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | iso);
            bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 2 Mbit/s data.
            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(mcr, (frozen | fdEnable) & ~halt);
            WaitForBusIntegration();
            can.SetHostAck(false);
            can.QueueReplayFrame("123##5A5");
            RunFor(58499); // In switched FD, the ACK still ends at the nominal bit rate.
            Equal(0, bus.ReadDoubleWord(esr) & (bit0Error | errorInterrupt), "Switched FD waits until the nominal ACK ends");
            RunFor(1);
            Equal(bit0Error | errorInterrupt, bus.ReadDoubleWord(esr) & (bit0Error | errorInterrupt), "Switched FD reports missing peer ACK as a nominal BIT0 error");
            RunFor(200000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Switched FD also drops an unacknowledged frame in listen-only mode");
            Equal(counters, bus.ReadDoubleWord(ecr), "Unacknowledged FD leaves the counters frozen");
            can.SetHostAck(true);
        }

        private static void CheckLegacyMailboxMasks(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, disable = 1u << 31, rxEmpty = 4u << 24;
            const uint exactMask = 0x1ffc0000, rangeMask = 0x1c000000;
            const uint mailboxFlags = (1u << 14) | (1u << 15);
            var cases = new (uint Index, ulong MaskOffset, uint Identifier, uint RangeIdentifier, byte Payload)[]
            {
                (14, 0x14, 0x621, 0x6a1, 0xaa),
                (15, 0x18, 0x722, 0x7b2, 0xbb),
            };

            can.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | 15;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            for(var index = 0u; index <= 15; index++)
            {
                bus.WriteDoubleWord(address + Mailbox0 + index * MailboxStride, 0);
            }
            foreach(var test in cases)
            {
                var mailbox = address + Mailbox0 + test.Index * MailboxStride;
                bus.WriteDoubleWord(mailbox + 4, test.Identifier << 18);
                bus.WriteDoubleWord(mailbox, rxEmpty);
                bus.WriteDoubleWord(address + test.MaskOffset, exactMask);
            }

            bus.WriteDoubleWord(mcr, frozen | disable);
            foreach(var test in cases)
            {
                bus.WriteDoubleWord(address + test.MaskOffset, rangeMask);
            }
            bus.WriteDoubleWord(mcr, frozen);
            foreach(var test in cases)
            {
                Equal(exactMask, bus.ReadDoubleWord(address + test.MaskOffset), $"Module Disable protects RX{test.Index}MASK");
            }
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            foreach(var test in cases)
            {
                bus.WriteDoubleWord(address + test.MaskOffset, rangeMask);
                can.OnFrameReceived(new CANMessageFrame(test.RangeIdentifier, new[] { test.Payload }));
                Equal(0, bus.ReadDoubleWord(flags) & mailboxFlags, $"A Normal-mode mask write keeps MB{test.Index} matching exact");
            }

            bus.WriteDoubleWord(mcr, frozen);
            foreach(var test in cases)
            {
                bus.WriteDoubleWord(address + test.MaskOffset, rangeMask);
                Equal(rangeMask, bus.ReadDoubleWord(address + test.MaskOffset), $"Freeze accepts RX{test.Index}MASK writes");
            }
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            foreach(var test in cases)
            {
                can.OnFrameReceived(new CANMessageFrame(test.RangeIdentifier, new[] { test.Payload }));
                var mailbox = address + Mailbox0 + test.Index * MailboxStride;
                var flag = 1u << (int)test.Index;
                Equal(flag, bus.ReadDoubleWord(flags) & mailboxFlags, $"The new RX{test.Index}MASK admits the frame into MB{test.Index}");
                Equal(test.Payload, bus.ReadDoubleWord(mailbox + 8) >> 24, $"MB{test.Index} receives the range-matched payload");
                bus.WriteDoubleWord(flags, flag);
            }
        }

        private static void CheckClassicRawDLC(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var rx = address + Mailbox0;
            var tx = rx + MailboxStride;
            var flags = address + InterruptFlag1;
            var crcr = address + 0x44;
            const uint id = 0x123, halt = 1u << 28, noSelfReception = 1u << 17, fdEnable = 1u << 11;
            const uint txInactive = 8u << 24, txData = 12u << 24, remote = 1u << 20, rxEmpty = 4u << 24;
            const uint firstWord = 0x11223344, lastWord = 0x55667788;

            can.Reset();
            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | noSelfReception | 1;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            bus.WriteDoubleWord(rx, 0);
            bus.WriteDoubleWord(tx, txInactive);
            bus.WriteDoubleWord(tx + 4, id << 18);
            bus.WriteDoubleWord(tx + 8, firstWord);
            bus.WriteDoubleWord(tx + 12, lastWord);
            bus.WriteDoubleWord(address, frozen & ~halt);
            WaitForBusIntegration();

            void CheckTransmit(uint control, ulong duration, uint crc)
            {
                bus.WriteDoubleWord(flags, 2);
                bus.WriteDoubleWord(tx, control);
                RunFor(duration - 1);
                Equal(0, bus.ReadDoubleWord(flags) & 2, "raw DLC transmission pending just before EOF");
                RunFor(1);
                Equal(2, bus.ReadDoubleWord(flags) & 2, "raw DLC transmission completes on the expected bit");
                Equal(0x10000 | crc, bus.ReadDoubleWord(crcr), "CRC includes the raw DLC bits");
                RunFor(6000);
            }

            // The independent CRC uses the four DLC bits and only the eight classical data bytes.
            CheckTransmit(txData | (9u << 16), 218000, 0x6969);
            CheckTransmit(txData | (15u << 16), 218000, 0x5734);
            CheckTransmit(txData | remote | (15u << 16), 90000, 0x3c67);

            bus.WriteDoubleWord(flags, 2);
            bus.WriteDoubleWord(tx, txData | (9u << 16));
            can.QueueReplayFrame("123#1122334455667788");
            RunFor(39999);
            Equal(0, bus.ReadDoubleWord(address + 0x1c) & 0xff, "DLC contenders agree before the last DLC bit");
            RunFor(1);
            Equal(8, bus.ReadDoubleWord(address + 0x1c) & 0xff, "DLC 9 loses to dominant DLC 8 bit after arbitration");
            Equal(0, bus.ReadDoubleWord(flags) & 2, "a DLC collision leaves the mailbox pending for retry");
            RunFor(300000);
            Equal(2, bus.ReadDoubleWord(flags) & 2, "raw DLC frame retransmits after contention");
            Equal(0x16969, bus.ReadDoubleWord(crcr), "retry preserves the raw DLC in the CRC");
            bus.WriteDoubleWord(tx, txInactive);

            bus.WriteDoubleWord(rx + 4, id << 18);
            bus.WriteDoubleWord(rx, rxEmpty);
            can.QueueReplayFrame("123#1122334455667788_9");
            RunFor(219999);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "classic raw DLC replay waits for move-in");
            RunFor(1 + ReplayMailboxCompletionMargin);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "classic raw DLC replay reaches the receive mailbox");
            Equal(9u << 16, bus.ReadDoubleWord(rx) & 0xf0000, "RX mailbox preserves raw DLC 9");
            Equal(firstWord, bus.ReadDoubleWord(rx + 8), "classic raw DLC first data word");
            Equal(lastWord, bus.ReadDoubleWord(rx + 12), "classic raw DLC second data word");
            bus.ReadDoubleWord(address + 8); // Unlock the RX mailbox.
            RunFor(4000 - ReplayMailboxCompletionMargin);

            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address, frozen | fdEnable);
            bus.WriteDoubleWord(address + EnhancedFifoControl, 1u << 31);
            bus.WriteDoubleWord(address + 0x3000, (id << 16) | 0xfff);
            bus.WriteDoubleWord(address, (frozen | fdEnable) & ~halt);
            WaitForBusIntegration();
            can.QueueReplayFrame("123#1122334455667788_F");
            RunFor(220000);
            Equal(15u << 16, bus.ReadDoubleWord(address + 0x2000) & 0xf0000, "Enhanced FIFO preserves raw DLC 15");
            Equal(lastWord, bus.ReadDoubleWord(address + 0x200c), "Enhanced FIFO stores eight classical data bytes");
            RunFor(4000);
        }

        private static void CheckExpandedBitTiming(IMachine machine, IBusController bus)
        {
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var mcr = address + ModuleConfiguration;
            var ctrl1 = address + 4;
            var timer = address + 8;
            var ctrl2 = address + 0x34;
            var cbt = address + 0x50;
            var eprs = address + 0xbf0;
            var encbt = address + 0xbf4;
            var edcbt = address + 0xbf8;
            var fdctrl = address + 0xc00;
            var fdcbt = address + 0xc04;
            const uint halt = 1u << 28, bte = 1u << 13, btf = 1u << 31;
            const uint classicTiming = 0x01320004, legacyNominal = 0x802010c2, legacyData = 0x00200841;
            const uint delayAndRate = 0x80009300, rateSwitch = 1u << 31;
            const uint prescalers = 0x00050001, nominal = 0x00401004, data = 0x00401008;

            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            can.Reset();
            var frozen = bus.ReadDoubleWord(mcr);
            bus.WriteDoubleWord(mcr, frozen | (1u << 31)); // Select FXOSC while MDIS is asserted.
            bus.WriteDoubleWord(ctrl1, 0);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(ctrl1, classicTiming);
            bus.WriteDoubleWord(cbt, legacyNominal);
            bus.WriteDoubleWord(ctrl1, 0);
            Equal(classicTiming, bus.ReadDoubleWord(ctrl1), "CBT.BTF protects CTRL1 timing writes");
            bus.WriteDoubleWord(fdcbt, legacyData);
            bus.WriteDoubleWord(fdctrl, delayAndRate);

            bus.WriteDoubleWord(eprs, uint.MaxValue);
            Equal(0, bus.ReadDoubleWord(eprs), "EPRS reads zero with BTE clear");
            var legacyControl = bus.ReadDoubleWord(ctrl2);
            bus.WriteDoubleWord(ctrl2, legacyControl | bte);
            Equal(0, bus.ReadDoubleWord(eprs), "EPRS ignored writes with BTE clear");
            Equal(0, bus.ReadDoubleWord(ctrl1), "BTE masks legacy CTRL1 timing fields");
            Equal(btf, bus.ReadDoubleWord(cbt), "BTE masks legacy CBT timing fields");
            Equal(0, bus.ReadDoubleWord(fdcbt), "BTE masks FDCBT");
            Equal(rateSwitch, bus.ReadDoubleWord(fdctrl), "BTE masks FDCTRL compensation fields");

            bus.WriteDoubleWord(ctrl1, 0);
            bus.WriteDoubleWord(cbt, btf);
            bus.WriteDoubleWord(fdcbt, 0);
            bus.WriteDoubleWord(fdctrl, rateSwitch);
            bus.WriteDoubleWord(eprs, prescalers | 0xfc00fc00u); // Reserved bits are ignored.
            bus.WriteDoubleWord(encbt, nominal);
            bus.WriteDoubleWord(edcbt, data);
            Equal(prescalers, bus.ReadDoubleWord(eprs), "EPRS prescaler fields");
            Equal(nominal, bus.ReadDoubleWord(encbt), "ENCBT nominal segments");
            Equal(data, bus.ReadDoubleWord(edcbt), "EDCBT data segments");

            bus.WriteDoubleWord(timer, 0);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            bus.WriteDoubleWord(eprs, 0);
            bus.WriteDoubleWord(encbt, 0);
            bus.WriteDoubleWord(edcbt, 0);
            Equal(prescalers, bus.ReadDoubleWord(eprs), "EPRS is protected while running");
            Equal(nominal, bus.ReadDoubleWord(encbt), "ENCBT is protected while running");
            Equal(data, bus.ReadDoubleWord(edcbt), "EDCBT is protected while running");
            RunFor(999);
            Equal(0, bus.ReadDoubleWord(timer), "BTE TIMER before first 16-cycle nominal bit");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(timer), "BTE TIMER after first 16-cycle nominal bit");
            RunFor(10_000); // The first nominal bit was measured above.

            var mailbox = address + Mailbox0;
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
            bus.WriteDoubleWord(mailbox, 0x0c010000);
            RunFor(55999); // 2 µs arbitration window and 54 nominal bits.
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "BTE classic TX pending before EOF");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "BTE classic TX completes at 1 Mbit/s");

            CompleteSoftwareReset(bus, mcr, frozen);
            Equal(bte, bus.ReadDoubleWord(ctrl2) & bte, "SOFTRST retains BTE");
            Equal(prescalers, bus.ReadDoubleWord(eprs), "SOFTRST retains EPRS");
            Equal(nominal, bus.ReadDoubleWord(encbt), "SOFTRST retains ENCBT");
            Equal(data, bus.ReadDoubleWord(edcbt), "SOFTRST retains EDCBT");
            bus.WriteDoubleWord(ctrl2, legacyControl);
            Equal(classicTiming, bus.ReadDoubleWord(ctrl1), "BTE clear exposes original CTRL1 timing");
            Equal(legacyNominal, bus.ReadDoubleWord(cbt), "BTE clear exposes original CBT timing");
            Equal(legacyData, bus.ReadDoubleWord(fdcbt), "BTE clear exposes original FDCBT timing");
            Equal(delayAndRate, bus.ReadDoubleWord(fdctrl), "BTE clear exposes original FDCTRL compensation");

            can.Reset();
            Equal(0, bus.ReadDoubleWord(ctrl2) & bte, "hardware reset clears BTE");
            Equal(0, bus.ReadDoubleWord(ctrl1), "hardware reset clears CTRL1 timing");
            Equal(0, bus.ReadDoubleWord(cbt), "hardware reset clears CBT timing");
            Equal(0, bus.ReadDoubleWord(fdcbt), "hardware reset clears FDCBT timing");
            Equal(0, bus.ReadDoubleWord(fdctrl), "hardware reset restores FDCTRL default");
            bus.WriteDoubleWord(ctrl2, legacyControl | bte);
            Equal(0, bus.ReadDoubleWord(eprs), "hardware reset clears EPRS");
            Equal(0, bus.ReadDoubleWord(encbt), "hardware reset clears ENCBT");
            Equal(0, bus.ReadDoubleWord(edcbt), "hardware reset clears EDCBT");
        }

        private static void CheckFDTransmission(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var mailbox = address + Mailbox0;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var fdctrl = address + 0xc00;
            var flags = address + InterruptFlag1;
            var ecr = address + 0x1c;
            var esr = address + 0x20;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12, bte = 1u << 13;
            const uint rateSwitch = 1u << 31, payload32 = 2u << 16;
            const uint ackError = 1u << 13, bit0Error = 1u << 14, bit1Error = 1u << 15;
            const uint fastErrorMask = 1u << 31;
            const uint nominalError = 1u << 1, fastError = 1u << 20, overrun = 1u << 21;
            const uint fastBit0Error = 1u << 30, fastBit1Error = 1u << 31;
            const uint transmitting = 1u << 6, errorFlags = nominalError | bit0Error | bit1Error | fastError | fastBit0Error | fastBit1Error;
            CANMessageFrame transmitted = null;
            can.FrameSent += frame => transmitted = frame;
            RunFor(6000);
            can.Reset();
            var frozen = bus.ReadDoubleWord(mcr) | fdEnable;
            var legacyControl = bus.ReadDoubleWord(ctrl2);

            void Configure(bool expanded, bool isoFrame)
            {
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(fdctrl, payload32 | rateSwitch);
                bus.WriteDoubleWord(ctrl2, legacyControl | (isoFrame ? iso : 0) | (expanded ? bte : 0));
                if(expanded)
                {
                    bus.WriteDoubleWord(address + 0xbf0, 1); // Nominal prescaler 2; data prescaler 1.
                    bus.WriteDoubleWord(address + 0xbf4, 0x0040300a); // 16 nominal Tq.
                    bus.WriteDoubleWord(address + 0xbf8, 0x00401004); // 8 data Tq.
                }
                else
                {
                    bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 16 nominal Tq, prescaler 2.
                    bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 8 data Tq, prescaler 1.
                }
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
            }

            void Arm(uint dlc, bool brs = true)
            {
                transmitted = null;
                bus.WriteDoubleWord(flags, 1);
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                for(var i = 0ul; i < 20; i += 4)
                {
                    bus.WriteDoubleWord(mailbox + 8 + i, 0xa5a5a5a5);
                }
                bus.WriteDoubleWord(mailbox, 0x8c000000 | (brs ? 1u << 30 : 0) | (dlc << 16));
            }

            void ExpectCompletion(ulong remaining, uint bytes, bool brs, string description)
            {
                RunFor(remaining - 1);
                Equal(0, bus.ReadDoubleWord(flags) & 1, $"{description} pending before EOF");
                Equal(0, transmitted == null ? 0u : 1u, $"{description} delivers no frame early");
                RunFor(1);
                Equal(1, bus.ReadDoubleWord(flags) & 1, $"{description} completes at EOF");
                Equal(1, transmitted?.FDFormat == true ? 1u : 0u, $"{description} delivers an FD frame");
                Equal(brs ? 1u : 0u, transmitted.BitRateSwitch ? 1u : 0u, $"{description} transmitted BRS");
                Equal(bytes, (uint)transmitted.Data.Length, $"{description} payload size");
                Equal(0xa5, transmitted.Data[^1], $"{description} last payload byte");
                RunFor(6000);
            }

            Configure(expanded: false, isoFrame: true);
            bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | fastErrorMask);
            Equal(fastErrorMask, bus.ReadDoubleWord(ctrl2) & fastErrorMask, "ERRMSK_FAST is writable in Normal mode");
            bus.WriteDoubleWord(address + 8, 0);
            Arm(1);
            RunFor(35749);
            Equal(17, bus.ReadDoubleWord(address + 8), "FD TIMER counts nominal bits up to the mixed BRS bit");
            RunFor(1);
            Equal(18, bus.ReadDoubleWord(address + 8), "FD TIMER counts the mixed BRS bit once");
            RunFor(499);
            Equal(18, bus.ReadDoubleWord(address + 8), "FD TIMER waits for the full fast bit");
            RunFor(1);
            Equal(19, bus.ReadDoubleWord(address + 8), "FD TIMER counts fast bits every 500 ns");
            RunFor(20249);
            Equal(58, bus.ReadDoubleWord(address + 8), "FD TIMER waits through the mixed CRC delimiter");
            RunFor(1);
            Equal(59, bus.ReadDoubleWord(address + 8), "FD TIMER counts the CRC delimiter once");
            RunFor(1999);
            Equal(59, bus.ReadDoubleWord(address + 8), "FD ACK has nominal timing");
            RunFor(1);
            Equal(60, bus.ReadDoubleWord(address + 8), "FD TIMER counts the nominal ACK bit");
            ExpectCompletion(16000, 1, true, "ISO FD CRC-17");
            Equal(71, bus.ReadDoubleWord(address + 8), "FD TIMER includes all 67 frame bits, initial slot and intermission");
            Arm(1);
            can.QueueReplayFrame("123##5A5");
            ExpectCompletion(74500, 1, true, "Identical FD transmitters share the same frame");
            bus.WriteDoubleWord(address + 8, 0);
            Arm(1, brs: false);
            RunFor(35750);
            Equal(17, bus.ReadDoubleWord(address + 8), "FD TIMER stays nominal with BRS clear");
            ExpectCompletion(102250, 1, false, "ISO FD without MB.BRS");
            Equal(0x07ab9, bus.ReadDoubleWord(address + 0xc08), "ISO FD CRC-17 includes dominant BRS");

            can.SetHostAck(false);
            Arm(1);
            RunFor(3000); // Clear FDRATE after the first attempt has started.
            bus.WriteDoubleWord(fdctrl, payload32);
            RunFor(55499);
            Equal(0, bus.ReadDoubleWord(ecr) & 0xff, "FD TEC is unchanged before the fast attempt's ACK ends");
            RunFor(1);
            Equal(8, bus.ReadDoubleWord(ecr) & 0xff, "FD missing ACK increments TEC at the nominal ACK boundary");
            Equal(ackError, bus.ReadDoubleWord(esr) & ackError, "FD missing ACK sets ACKERR");
            can.SetHostAck(true);
            ExpectCompletion(170000, 1, false, "ISO FD retry after FDRATE cleared");
            Equal(0x07ab9, bus.ReadDoubleWord(address + 0xc08), "Retry publishes CRC for the BRS it actually sent");

            Configure(expanded: true, isoFrame: true);
            bus.WriteDoubleWord(address + 8, 0);
            Arm(11);
            RunFor(35624);
            Equal(17, bus.ReadDoubleWord(address + 8), "FD TIMER uses the programmed expanded sample point");
            RunFor(1);
            Equal(18, bus.ReadDoubleWord(address + 8), "Expanded BRS ends at the earlier bit boundary");
            ExpectCompletion(117375, 20, true, "ISO FD CRC-21 with BTE");
            Configure(expanded: true, isoFrame: false);
            Arm(11);
            ExpectCompletion(150500, 20, true, "Bosch non-ISO FD CRC-21 with BTE");

            var priorErrors = bus.ReadDoubleWord(ecr) & 0xff;
            Arm(1);
            can.QueueReplayFrame("123#A5");
            RunFor(31999);
            Equal(priorErrors, bus.ReadDoubleWord(ecr) & 0xff, "FD/classic collision pending until nominal FDF");
            RunFor(1);
            Equal(priorErrors + 8, bus.ReadDoubleWord(ecr) & 0xff, "FD/classic collision adds eight TEC at FDF");
            Equal(bit1Error, bus.ReadDoubleWord(esr) & bit1Error, "FD/classic collision sets nominal BIT1ERR");
            RunFor(200000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "FD retries after the classic collision");

            Configure(expanded: true, isoFrame: true);
            bus.ReadDoubleWord(esr);
            bus.WriteDoubleWord(esr, nominalError | fastError);
            Equal(0, bus.ReadDoubleWord(address + 0xbfc) & (1u << 31), "TDC is disabled for the CRC delimiter bit fault");
            priorErrors = bus.ReadDoubleWord(ecr);
            can.SetTransmitBitError(true);
            Arm(1);
            RunFor(55_999);
            Equal(priorErrors, bus.ReadDoubleWord(ecr), "the mixed CRC delimiter has not reached its data-rate sample");
            Equal(0, bus.ReadDoubleWord(esr) & errorFlags, "the mixed delimiter fault flags are clear before sampling");
            RunFor(1);
            var delimiterFaultCounters = priorErrors + (8u << 16) + 8;
            Equal(delimiterFaultCounters, bus.ReadDoubleWord(ecr), "the mixed CRC delimiter sample increments both TX counters");
            Equal(transmitting | fastError | fastBit1Error, bus.ReadDoubleWord(esr) & (transmitting | errorFlags),
                "the mixed delimiter records a fast bit mismatch while the transmitter finishes the bit");
            can.SetTransmitBitError(false);
            RunFor(499);
            Equal(transmitting, bus.ReadDoubleWord(esr) & transmitting, "the mixed delimiter still has one nanosecond left in its nominal-rate tail");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(esr) & transmitting, "nominal error signaling starts after the mixed delimiter tail");
            Equal(delimiterFaultCounters, bus.ReadDoubleWord(ecr), "starting the error flag does not count the fault again");
            ExpectCompletion(106500, 1, true, "FD retry after nominal error flag and intermission");
            Equal(7, bus.ReadDoubleWord(ecr) >> 16, "a successful BRS retry decrements the fast TX counter");

            bus.ReadDoubleWord(esr);
            bus.WriteDoubleWord(esr, nominalError | fastError);
            priorErrors = bus.ReadDoubleWord(ecr);
            can.SetTransmitBitError(true);
            Arm(1, brs: false);
            RunFor(120_000); // 2 µs arbitration and 59 nominal bits through the CRC delimiter.
            Equal(priorErrors + 8, bus.ReadDoubleWord(ecr), "the BRS-clear delimiter fault leaves the fast TX counter unchanged");
            Equal(nominalError | bit1Error, bus.ReadDoubleWord(esr) & errorFlags, "the BRS-clear delimiter records a nominal bit fault");
            can.SetTransmitBitError(false);
            ExpectCompletion(170_000, 1, false, "FD without BRS retries after nominal error signaling");

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(ecr, bus.ReadDoubleWord(ecr) & 0xffff); // Isolate the subsequent fast-bit test.
            Configure(expanded: false, isoFrame: true);
            bus.ReadDoubleWord(esr);
            bus.WriteDoubleWord(esr, nominalError | fastError);
            priorErrors = bus.ReadDoubleWord(ecr) & 0xff;
            can.SetTransmitFastBitError(true);
            Arm(1);
            RunFor(38_249); // The mixed BRS bit and five 500 ns bits up to the first recessive DLC bit.
            Equal(priorErrors, bus.ReadDoubleWord(ecr), "error counters remain unchanged until the fast bit ends");
            RunFor(1);
            Equal((8u << 16) | (priorErrors + 8), bus.ReadDoubleWord(ecr), "fast bit error increments both TX counters");
            Equal(fastError | fastBit1Error, bus.ReadDoubleWord(esr) & errorFlags,
                "fast bit fault sets only BIT1ERR_FAST and ERRINT_FAST");
            Equal(fastError, bus.ReadDoubleWord(esr) & (fastError | fastBit1Error), "ESR1 read clears the detail but keeps the fast interrupt pending");
            Equal(0, can.BusError.IsSet ? 1u : 0u, "fast error IRQ stays low while masked");
            bus.WriteDoubleWord(ctrl2, legacyControl | iso | fastErrorMask);
            Equal(1, can.BusError.IsSet ? 1u : 0u, "enabling ERRMSK_FAST asserts the pending bus error IRQ");
            bus.WriteDoubleWord(esr, nominalError);
            Equal(1, can.BusError.IsSet ? 1u : 0u, "W1C of nominal ERRINT preserves the fast interrupt");
            bus.WriteDoubleWord(esr, fastError);
            Equal(0, can.BusError.IsSet ? 1u : 0u, "W1C of ERRINT_FAST releases the bus error IRQ");
            bus.WriteDoubleWord(ecr, 0);
            Equal(8, bus.ReadDoubleWord(ecr) >> 16, "Normal mode cannot clear the fast TX counter");
            can.SetTransmitFastBitError(false);
            ExpectCompletion(106_500, 1, true, "fast bit error retries after nominal error flag and intermission");
            Equal(7, bus.ReadDoubleWord(ecr) >> 16, "a successful switched transmission decrements the fast TX counter");

            can.SetTransmitFastBitError(true);
            Arm(1, brs: false);
            ExpectCompletion(138_000, 1, false, "no switched data phase means no fast bit error");
            Equal(7, bus.ReadDoubleWord(ecr) >> 16, "a nominal-rate transmission preserves the fast TX counter");
            can.SetTransmitFastBitError(false);
            bus.WriteDoubleWord(mcr, frozen);
            var nominalCounters = bus.ReadDoubleWord(ecr) & 0xffff;
            bus.WriteDoubleWord(ecr, (1u << 16) | nominalCounters);
            Equal(7, bus.ReadDoubleWord(ecr) >> 16, "Freeze rejects nonzero writes to the fast TX counter");
            bus.WriteDoubleWord(ecr, nominalCounters);
            Equal(0, bus.ReadDoubleWord(ecr) >> 16, "Freeze accepts zero for the fast TX counter");

            Configure(expanded: false, isoFrame: true);
            bus.WriteDoubleWord(ctrl2, legacyControl | iso | fastErrorMask);
            bus.WriteDoubleWord(esr, nominalError | fastError | overrun);
            priorErrors = bus.ReadDoubleWord(ecr);
            can.SetTransmitFastBitError(true, transmittedDominant: true);
            Arm(1);
            RunFor(36_249); // Error-active ESI is the first dominant bit after the mixed BRS bit.
            Equal(priorErrors, bus.ReadDoubleWord(ecr), "the dominant ESI has not finished at 36249 ns");
            Equal(0, bus.ReadDoubleWord(esr) & (errorFlags | overrun), "no bit error before ESI ends");
            Equal(0, can.BusError.IsSet ? 1u : 0u, "the fast error IRQ remains low before ESI ends");
            RunFor(1);
            const uint txCounterStep = (1u << 16) | 1, fastTxFault = 8 * txCounterStep;
            Equal(priorErrors + fastTxFault, bus.ReadDoubleWord(ecr), "a recessive ESI readback increments both TX counters at 36250 ns");
            Equal(fastError | fastBit0Error, bus.ReadDoubleWord(esr) & (errorFlags | overrun),
                "the dominant bit mismatch sets only BIT0ERR_FAST and ERRINT_FAST");
            Equal(fastError, bus.ReadDoubleWord(esr) & errorFlags, "reading ESR1 clears BIT0ERR_FAST and preserves ERRINT_FAST");
            Equal(1, can.BusError.IsSet ? 1u : 0u, "the fast error IRQ stays asserted after the detail read");
            bus.WriteDoubleWord(esr, fastError);
            Equal(0, can.BusError.IsSet ? 1u : 0u, "W1C releases the dominant bit error IRQ");

            RunFor(2 * (34_000 + 34_250)); // Two retries, each following an error frame and intermission.
            Equal(priorErrors + 3 * fastTxFault, bus.ReadDoubleWord(ecr), "each failed ESI retry increments both TX counters once");
            Equal(fastError | fastBit0Error | overrun, bus.ReadDoubleWord(esr) & (errorFlags | overrun),
                "two unread BIT0ERR_FAST events set ERROVR");
            bus.WriteDoubleWord(esr, fastError | overrun);
            Equal(0, bus.ReadDoubleWord(esr) & (errorFlags | overrun), "W1C clears the pending fast error and overrun");
            can.SetTransmitFastBitError(false);
            ExpectCompletion(106_500, 1, true, "FD retry after the dominant ESI fault clears");
            Equal(priorErrors + 3 * fastTxFault - txCounterStep, bus.ReadDoubleWord(ecr), "a successful retry decrements both TX counters");

            can.Reset();
            Equal(0, bus.ReadDoubleWord(ctrl2) & fastErrorMask, "hardware reset clears ERRMSK_FAST");
            Equal(0, bus.ReadDoubleWord(address + 0x44), "Hardware reset clears CRCR");
            Equal(0, bus.ReadDoubleWord(address + 0xc08), "Hardware reset clears FDCRC");
            Configure(expanded: false, isoFrame: true);
            var receiveMailbox = mailbox + 40; // Region 0 uses 32-byte payloads.
            bus.WriteDoubleWord(receiveMailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(receiveMailbox, 4u << 24);
            can.SetHostAck(false);
            Arm(1);
            RunFor(58500 + 15 * 90500);
            Equal(128, bus.ReadDoubleWord(ecr) & 0xff, "Sixteen missing ACKs enter error passive");
            can.SetHostAck(true);
            ExpectCompletion(50_000 + 72_500, 1, true, "Error-passive FD retry after 25 nominal bits of error and suspension");
            Equal(127, bus.ReadDoubleWord(ecr) & 0xff, "Passive FD success returns the sender to error active");
            Equal(1u << 29, bus.ReadDoubleWord(receiveMailbox) & (1u << 29), "RX retains the attempt's recessive ESI");
            Equal(0x03c02, bus.ReadDoubleWord(address + 0xc08), "ISO FD CRC-17 retains the attempt's recessive ESI");
        }

        private static void CheckFDTransmitPayloadPadding(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can3"];
            var instance = Instances[3];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var flags = address + InterruptFlag1;
            var neighbor = address + Mailbox0 + MailboxStride;
            const uint halt = 1u << 28, fdEnable = 1u << 11, noSelfReception = 1u << 17, iso = 1u << 12;
            const uint sentinel = 0x08deadbe; // MB1 is TX inactive.
            var transmitted = new List<CANMessageFrame>();

            can.Reset();
            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | (instance.Mailboxes - 1) | fdEnable | noSelfReception;
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            bus.WriteDoubleWord(ctrl2, bus.ReadDoubleWord(ctrl2) | iso);
            bus.WriteDoubleWord(address + 0xc00, 0); // Eight-byte mailbox payloads.
            bus.WriteDoubleWord(neighbor, sentinel);
            bus.WriteDoubleWord(mcr, frozen & ~halt);

            void CheckMailbox(uint index, uint dlc, uint expectedLength)
            {
                var mailbox = address + Mailbox0 + index * MailboxStride;
                var flag = 1u << (int)index;
                var description = $"FD TX from 8-byte MB{index} with DLC {dlc}";
                transmitted.Clear();
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0x01020304);
                bus.WriteDoubleWord(mailbox + 12, 0x05060708);
                bus.WriteDoubleWord(mailbox, 0x8c000000 | (dlc << 16));
                RunFor(2000000);

                Equal(flag, bus.ReadDoubleWord(flags) & flag, $"{description} completes");
                Equal(1, (uint)transmitted.Count, $"{description} sends one frame");
                var payload = transmitted[0].Data;
                Equal(expectedLength, (uint)payload.Length, $"{description} wire length");
                for(var i = 0; i < payload.Length; i++)
                {
                    Equal(i < 8 ? (uint)(i + 1) : 0xcc, payload[i], $"{description} byte {i}");
                }
            }

            can.FrameSent += transmitted.Add;
            try
            {
                CheckMailbox(0, 9, 12);
                Equal(sentinel, bus.ReadDoubleWord(neighbor), "FD TX leaves the adjacent mailbox intact");
                CheckMailbox(instance.Mailboxes - 1, 15, 64);
            }
            finally
            {
                can.FrameSent -= transmitted.Add;
            }
        }

        private static void CheckTransmitCRC(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var ctrl2 = address + 0x34;
            var crcr = address + 0x44;
            var fdcrc = address + 0xc08;
            const uint halt = 1u << 28, noSelfReception = 1u << 17, fdEnable = 1u << 11;
            const uint iso = 1u << 12, fdAndBrs = 3u << 30, payload32 = 2u << 16, fdRate = 1u << 31;
            const uint classicMailbox = 32, iso17Mailbox = 3, iso21Mailbox = 4, stuffedMailbox = 5, nonISOMailbox = 6;
            const uint classicCRC = 0x040c, iso17CRC = 0x10714, iso21CRC = 0x08c478, nonISOCRC = 0x18bc6;

            can.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            const uint maxMailboxMask = 0x7f;
            var frozen = (bus.ReadDoubleWord(mcr) & ~maxMailboxMask) | noSelfReception | 63;
            var ctrl2Reset = bus.ReadDoubleWord(ctrl2);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            // Initialize scratch mailbox RAM before either layout interprets its C/S words.
            for(var offset = 0ul; offset < 0x400; offset += sizeof(uint))
            {
                bus.WriteDoubleWord(address + Mailbox0 + offset, 0);
            }
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            void CheckCRC(uint mailbox, uint crc, string description)
            {
                Equal((mailbox << 16) | (crc & 0x7fff), bus.ReadDoubleWord(crcr), $"{description} CRCR");
                Equal((mailbox << 24) | crc, bus.ReadDoubleWord(fdcrc), $"{description} FDCRC");
            }

            void CheckCompletion(uint mailbox, bool complete, string description)
            {
                var flags = address + (mailbox < 32 ? InterruptFlag1 : InterruptFlag2);
                var bit = 1u << (int)(mailbox % 32);
                Equal(complete ? bit : 0, bus.ReadDoubleWord(flags) & bit, $"{description} IFLAG");
            }

            void Arm(uint mailbox, uint dlc, bool flexible, uint id = 0x123, uint data = 0xa5a5a5a5)
            {
                var mb = address + Mailbox0 + (flexible ? 40 : MailboxStride) * mailbox;
                var flags = address + (mailbox < 32 ? InterruptFlag1 : InterruptFlag2);
                bus.WriteDoubleWord(flags, 1u << (int)(mailbox % 32));
                bus.WriteDoubleWord(mb + 4, id << 18);
                var bytes = dlc == 11 ? 20u : dlc;
                for(var i = 0u; i < bytes; i += 4)
                {
                    bus.WriteDoubleWord(mb + 8 + i, data);
                }
                bus.WriteDoubleWord(mb, 0x0c000000 | (flexible ? fdAndBrs : 0) | (dlc << 16));
            }

            CheckCRC(0, 0, "reset value");
            Arm(classicMailbox, 1, flexible: false);
            RunFor(109999);
            CheckCompletion(classicMailbox, false, "classic frame before EOF");
            CheckCRC(0, 0, "classic frame still in flight");
            RunFor(1);
            CheckCompletion(classicMailbox, true, "classic frame at EOF");
            CheckCRC(classicMailbox, classicCRC, "classic CRC-15 with FDEN clear");
            RunFor(6000);

            frozen = (frozen & ~maxMailboxMask) | fdEnable | 11;
            bus.WriteDoubleWord(mcr, frozen & ~fdEnable);
            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(address + 0x50, 0x802010c2);
            bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 2 Mbit/s data.
            bus.WriteDoubleWord(address + 0xc00, payload32 | fdRate);
            bus.WriteDoubleWord(ctrl2, ctrl2Reset | iso);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            WaitForBusIntegration();

            Arm(iso17Mailbox, 1, flexible: true);
            RunFor(74499);
            CheckCompletion(iso17Mailbox, false, "ISO FD CRC-17 before EOF");
            CheckCRC(classicMailbox, classicCRC, "ISO FD frame still in flight");
            RunFor(1);
            CheckCompletion(iso17Mailbox, true, "ISO FD CRC-17 at EOF");
            CheckCRC(iso17Mailbox, iso17CRC, "ISO FD CRC-17");
            RunFor(6000);

            can.SetHostAck(false);
            Arm(iso21Mailbox, 11, flexible: true);
            RunFor(137000); // ACK ends eight nominal bits before EOF.
            Equal(8, bus.ReadDoubleWord(address + 0x1c) & 0xff, "ISO FD CRC-21 fails without ACK");
            CheckCompletion(iso21Mailbox, false, "unacknowledged ISO FD CRC-21");
            CheckCRC(iso17Mailbox, iso17CRC, "failed attempt retains the prior CRC");
            can.SetHostAck(true);
            RunFor(240000);
            CheckCompletion(iso21Mailbox, true, "acknowledged ISO FD CRC-21 retry");
            CheckCRC(iso21Mailbox, iso21CRC, "ISO FD CRC-21");

            Arm(stuffedMailbox, 8, flexible: true, id: 0, data: 0);
            RunFor(160000);
            CheckCompletion(stuffedMailbox, true, "ISO FD with fifteen dynamic stuff bits");
            CheckCRC(stuffedMailbox, 0x10243, "ISO FD CRC-17 includes stuffed bits and the modulo-eight count");

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(ctrl2, ctrl2Reset & ~iso);
            bus.WriteDoubleWord(mcr, frozen & ~halt);
            Arm(nonISOMailbox, 1, flexible: true);
            RunFor(100000);
            CheckCompletion(nonISOMailbox, true, "Bosch non-ISO FD CRC-17");
            CheckCRC(nonISOMailbox, nonISOCRC, "Bosch non-ISO FD CRC-17");

            CompleteSoftwareReset(bus, mcr, frozen);
            CheckCRC(0, 0, "MCR.SOFTRST clears the transmit CRC registers");
        }

        private static void CheckSelfWakeUp(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var esr = address + 0x20;
            var flags = address + InterruptFlag1;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28, wakeMask = 1u << 26, selfWake = 1u << 22;
            const uint filteredWakeSource = 1u << 19;
            const uint softReset = 1u << 25;
            const uint lowPower = 1u << 20, doze = 1u << 18, wakeFlag = 1, frameId = 0x123;

            can.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            for(var i = 0u; i < 16; i++)
            {
                bus.WriteDoubleWord(mailbox + i * MailboxStride, 0);
            }
            bus.WriteDoubleWord(mailbox + 4, frameId << 18);
            bus.WriteDoubleWord(mailbox, 4u << 24);
            var normal = bus.ReadDoubleWord(mcr) & ~halt;
            bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) | filteredWakeSource);
            Equal(filteredWakeSource, bus.ReadDoubleWord(mcr) & filteredWakeSource, "Freeze allows WAKSRC selection");
            bus.WriteDoubleWord(mcr, bus.ReadDoubleWord(mcr) & ~filteredWakeSource);
            bus.WriteDoubleWord(mcr, normal | selfWake);
            bus.WriteDoubleWord(mcr, normal | selfWake | doze);
            Equal(lowPower | doze, bus.ReadDoubleWord(mcr) & (lowPower | doze), "FlexCAN is in Doze");
            bus.WriteDoubleWord(mcr, normal | selfWake | doze | softReset);
            Equal(lowPower | doze, bus.ReadDoubleWord(mcr) & (lowPower | doze), "SOFTRST preserves Doze while clocks are stopped");
            bus.WriteDoubleWord(mcr, normal | doze | filteredWakeSource);
            Equal(selfWake, bus.ReadDoubleWord(mcr) & (selfWake | filteredWakeSource),
                "Doze protects SLFWAK and WAKSRC");

            can.QueueReplayFrame("123#A5");
            RunFor(1999);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "Wake flag waits for the start of frame");
            RunFor(1);
            Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "Wake flag latches with WAKMSK clear");
            Equal(0, bus.ReadDoubleWord(mcr) & (lowPower | doze), "Self wake clears Doze");
            Equal(0, can.WakeUp.IsSet ? 1u : 0u, "WAKMSK clear suppresses the IRQ");
            RunFor(120000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "The wake-up frame is not received");

            bus.WriteDoubleWord(mcr, normal | selfWake | wakeMask);
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "Unmasking a latched event asserts the wake IRQ");
            Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "Wake does not assert a mailbox IRQ");
            bus.WriteDoubleWord(mcr, normal | wakeMask);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "SLFWAK clear hides the wake flag");
            Equal(0, can.WakeUp.IsSet ? 1u : 0u, "SLFWAK clear deasserts the wake IRQ");
            bus.WriteDoubleWord(esr, wakeFlag);
            bus.WriteDoubleWord(mcr, normal | selfWake | wakeMask);
            Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "W1C with SLFWAK clear does not acknowledge the latched wake");
            bus.WriteDoubleWord(esr, 0);
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "A zero write preserves the wake IRQ");
            bus.WriteDoubleWord(mcr, normal | selfWake);
            Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, "WAKMSK clear leaves the wake flag visible");
            Equal(0, can.WakeUp.IsSet ? 1u : 0u, "WAKMSK masks only the IRQ");
            bus.WriteDoubleWord(esr, wakeFlag);
            Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, "W1C clears WAKINT while only the IRQ is masked");
            bus.WriteDoubleWord(mcr, normal | selfWake | wakeMask);
            Equal(0, can.WakeUp.IsSet ? 1u : 0u, "Unmasking the acknowledged wake leaves the IRQ low");

            can.QueueReplayFrame("123#5A");
            RunFor(120000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "The first frame after bus idle is received");
            Equal(0x5a000000, bus.ReadDoubleWord(mailbox + 8), "Mailbox contains the frame after wake");
        }

        private static void CheckPhysicalSelfWakeUp(IMachine machine, IBusController bus)
        {
            const uint halt = 1u << 28, wakeMask = 1u << 26, selfWake = 1u << 22, doze = 1u << 18, wakeFlag = 1;
            for(var index = 0; index < Instances.Length; index++)
            {
                var instance = Instances[index];
                var can = (YuntuFlexCAN)machine[$"sysbus.can{index}"];
                var port = (YuntuGPIO)machine[$"sysbus.{instance.RxPort}"];
                var pin = instance.RxPin;
                var clock = IPCBase + 4 * instance.ClockIndex;
                var mcr = instance.BaseAddress + ModuleConfiguration;
                var esr = instance.BaseAddress + 0x20;
                var nvicOffset = (ulong)(4 * ((instance.WarningIRQ + 2) / 32));
                var nvicBit = 1u << ((instance.WarningIRQ + 2) % 32);

                can.Reset();
                bus.WriteDoubleWord(clock, ClockEnable);
                bus.WriteDoubleWord(instance.RxMuxRegister, 0);
                bus.WriteDoubleWord(NvicClearPending + nvicOffset, nvicBit);
                port.OnGPIO(pin, true);
                var normal = (bus.ReadDoubleWord(mcr) & ~halt) | selfWake | wakeMask;
                bus.WriteDoubleWord(mcr, normal);
                bus.WriteDoubleWord(mcr, normal | doze);

                port.OnGPIO(pin, false);
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"CAN{index} ignores a falling edge with its pad disconnected");
                bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"CAN{index} does not wake from remuxing a held-low pin");
                port.OnGPIO(pin, true);
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"CAN{index} ignores a dominant-to-recessive edge");
                port.OnGPIO(31, true);
                port.OnGPIO(31, false);
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"CAN{index} ignores other pins on the same port");

                bus.WriteDoubleWord(clock, 0);
                port.OnGPIO(pin, false);
                bus.WriteDoubleWord(clock, ClockEnable);
                Equal(0, bus.ReadDoubleWord(esr) & wakeFlag, $"CAN{index} ignores a wake edge while its IPC gate is closed");
                port.OnGPIO(pin, true);
                port.OnGPIO(pin, false);
                Equal(wakeFlag, bus.ReadDoubleWord(esr) & wakeFlag, $"CAN{index} wakes on the selected RX pin");
                Equal(0, bus.ReadDoubleWord(mcr) & doze, $"CAN{index} leaves Doze on that edge");
                Equal(nvicBit, bus.ReadDoubleWord(NvicSetPending + nvicOffset) & nvicBit, $"CAN{index} wakes through its NVIC line");
                Equal(0, bus.ReadDoubleWord(instance.BaseAddress + InterruptFlag1), $"CAN{index} receives no frame from a bare edge");
                port.OnGPIO(pin, true);
                bus.WriteDoubleWord(esr, wakeFlag);
                bus.WriteDoubleWord(NvicClearPending + nvicOffset, nvicBit);
                Equal(0, can.WakeUp.IsSet ? 1u : 0u, $"CAN{index} clears the wake source through ESR1.WAKINT");
            }
        }

        private static void CheckPretendedNetworking(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var other = (YuntuFlexCAN)machine["sysbus.can1"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mcr = address + ModuleConfiguration;
            var pnControl = address + 0xb00;
            var pnTiming = address + 0xb04;
            var pnStatus = address + 0xb08;
            var idFilter = address + 0xb0c;
            var wakeBuffer = address + 0xb40;
            const uint halt = 1u << 28, doze = 1u << 18, networkingEnable = 1u << 14;
            const uint matchFlag = 1u << 16, timeoutFlag = 1u << 17;
            const uint wakeMode = matchFlag | (2u << 8) | (3u << 2) | 3u;

            other.Reset();
            bus.WriteDoubleWord(IPCBase + 4 * Instances[1].ClockIndex, ClockEnable);
            var otherMcr = Instances[1].BaseAddress + ModuleConfiguration;
            bus.WriteDoubleWord(otherMcr, bus.ReadDoubleWord(otherMcr) | networkingEnable);
            Equal(0, bus.ReadDoubleWord(otherMcr) & networkingEnable, "PNET_EN is reserved on CAN1");

            can.Reset();
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s nominal.
            var frozen = bus.ReadDoubleWord(mcr) | networkingEnable;
            bus.WriteDoubleWord(mcr, frozen);
            Equal(networkingEnable, bus.ReadDoubleWord(mcr) & networkingEnable, "CAN0 supports PNET_EN in Freeze");
            bus.WriteDoubleWord(pnControl, wakeMode);
            bus.WriteDoubleWord(idFilter, 0x120u << 18);
            bus.WriteDoubleWord(idFilter + 4, 0x00020002); // DLC must be 2.
            bus.WriteDoubleWord(idFilter + 8, 0xa0000000);
            bus.WriteDoubleWord(idFilter + 16, (0x123u << 18) | (3u << 29)); // Standard data only.
            bus.WriteDoubleWord(idFilter + 20, 0xf0000000);
            var normal = frozen & ~halt;
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(mcr, normal & ~networkingEnable);
            Equal(networkingEnable, bus.ReadDoubleWord(mcr) & networkingEnable, "Normal mode protects PNET_EN");
            bus.WriteDoubleWord(idFilter, 0);
            Equal(0x120u << 18, bus.ReadDoubleWord(idFilter), "Normal mode protects PN filter criteria");
            bus.WriteDoubleWord(mcr, normal | doze);

            can.QueueReplayFrame("124#A155");
            can.QueueReplayFrame("123#B155");
            can.QueueReplayFrame("122#A1");
            can.OnFrameReceived(new CANMessageFrame(0x123, new byte[] { 0xa1, 0x55 }, fdFormat: true));
            RunFor(500_000);
            Equal(0, bus.ReadDoubleWord(pnStatus), "PN rejects an out-of-range ID, a payload mismatch, a wrong DLC and CAN FD");
            can.QueueReplayFrame("123#A155");
            RunFor(50_000);
            bus.WriteDoubleWord(FxoscControl, 0x1810);
            RunFor(25_000);
            StartFxosc(bus);
            RunFor(85_000);
            Equal(0, bus.ReadDoubleWord(pnStatus), "A frame spanning loss of the oscillator does not count as a PN match");
            can.QueueReplayFrame("120#A166");
            RunFor(2_000);
            Equal(0, bus.ReadDoubleWord(pnStatus), "PN does not match at SOF");
            RunFor(158_000);
            Equal(0x100, bus.ReadDoubleWord(pnStatus), "The first matched frame increments MCOUNTER without waking");
            Equal(doze, bus.ReadDoubleWord(mcr) & doze, "CAN0 still waits in Doze after the first match");
            can.QueueReplayFrame("123#AB77");
            RunFor(160_000);
            Equal(matchFlag | 0x200, bus.ReadDoubleWord(pnStatus), "Two matched frames raise WUMF and preserve the count");
            Equal(0, bus.ReadDoubleWord(mcr) & doze, "A matched wake event exits Doze");
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "WUMF requests the dedicated wake IRQ");
            Equal(0x120u << 18, bus.ReadDoubleWord(wakeBuffer + 4), "WMB0 stores the first matched identifier");
            Equal(0xa1660000, bus.ReadDoubleWord(wakeBuffer + 8), "WMB0 keeps data order and clears unused bytes");
            Equal(0x123u << 18, bus.ReadDoubleWord(wakeBuffer + 0x14), "WMB1 stores the second matched identifier");
            Equal(0xab770000, bus.ReadDoubleWord(wakeBuffer + 0x18), "WMB1 stores its own payload");
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1), "PN stores matches outside the ordinary mailbox flags");
            bus.WriteDoubleWord(pnStatus, matchFlag);
            Equal(0, can.WakeUp.IsSet ? 1u : 0u, "W1C clears the PN wake IRQ");

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(pnControl, (5u << 8) | (3u << 2) | 2u);
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(mcr, normal | doze);
            for(byte data = 1; data <= 5; data++)
            {
                can.OnFrameReceived(new CANMessageFrame(0x123, new[] { data }));
            }
            Equal(matchFlag | 0x500, bus.ReadDoubleWord(pnStatus), "A masked match still latches WUMF and the number of matches");
            Equal(doze, bus.ReadDoubleWord(mcr) & doze, "A masked PN match leaves the controller in Doze");
            Equal(0x02000000, bus.ReadDoubleWord(wakeBuffer + 8), "The first WMB retains the second of five matches");
            Equal(0x05000000, bus.ReadDoubleWord(wakeBuffer + 0x38), "The last WMB retains the fifth match");
            bus.WriteDoubleWord(pnControl, matchFlag);
            Equal(0, bus.ReadDoubleWord(mcr) & doze, "Unmasking WUMF wakes the controller from Doze");
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "Unmasking a latched PN match raises the IRQ");
            bus.WriteDoubleWord(pnStatus, matchFlag);

            bus.WriteDoubleWord(mcr, frozen);
            bus.WriteDoubleWord(pnTiming, 2);
            bus.WriteDoubleWord(pnControl, timeoutFlag | (wakeMode & ~matchFlag));
            bus.WriteDoubleWord(mcr, normal);
            bus.WriteDoubleWord(mcr, normal | doze);
            RunFor(128_000);
            bus.WriteDoubleWord(clock, 0);
            RunFor(400_000);
            Equal(0, bus.ReadDoubleWord(pnStatus), "A new PN session resets MCOUNTER and the clock gate pauses MATCHTO");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(127_999);
            Equal(0, bus.ReadDoubleWord(pnStatus), "MATCHTO waits through two full groups of 64 bit periods");
            RunFor(1);
            Equal(timeoutFlag, bus.ReadDoubleWord(pnStatus), "MATCHTO expires after 256 us of oscillator activity");
            Equal(1, can.WakeUp.IsSet ? 1u : 0u, "The timeout also asserts the wake IRQ");
            can.Reset();
            Equal(0, bus.ReadDoubleWord(pnStatus), "Module reset clears PN wake flags");
        }

        private static void CheckFDTransmitArbitrationDelay(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var esr2 = address + 0x38;
            var ctrl2 = address + 0x34;
            var flags = address + InterruptFlag1;
            var clock = IPCBase + 4 * instance.ClockIndex;
            const uint halt = 1u << 28, loopBack = 1u << 12, iso = 1u << 12;
            const uint fdEnable = 1u << 11, noSelfReception = 1u << 17;
            const uint tasdMask = 31u << 19, rxEmpty = 4u << 24, txInactive = 8u << 24;
            const uint statusValid = 1u << 14, statusInactive = 1u << 13;
            const uint fdTransmitOneByte = 0xcc010000;

            void CheckFrame(string name, bool receive, bool loopback, uint tasd, ulong deadline)
            {
                can.Reset();
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | 3u | fdEnable | noSelfReception;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004 | (loopback ? loopBack : 0));
                bus.WriteDoubleWord(address + 0x50, 0x802010c2); // Nominal bit 2 us, nominal tail 375 ns.
                bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // Data bit 500 ns, data tail 125 ns.
                bus.WriteDoubleWord(address + 0xc00, 1u << 31); // FDRATE, 8-byte payloads.
                bus.WriteDoubleWord(ctrl2, (bus.ReadDoubleWord(ctrl2) & ~tasdMask) | iso | (tasd << 19));
                bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox, receive ? rxEmpty : txInactive);
                bus.WriteDoubleWord(mailbox + MailboxStride, txInactive);
                bus.WriteDoubleWord(mailbox + 2 * MailboxStride, 0);
                bus.WriteDoubleWord(mailbox + 3 * MailboxStride, rxEmpty);
                bus.WriteDoubleWord(address, frozen & ~halt);
                if(!loopback)
                {
                    WaitForBusIntegration();
                }
                if(receive)
                {
                    can.QueueReplayFrame("123##5A5");
                }
                else
                {
                    bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                    bus.WriteDoubleWord(mailbox, fdTransmitOneByte);
                }

                RunFor(20_000);
                bus.WriteDoubleWord(mailbox + MailboxStride, rxEmpty);
                Equal(0, bus.ReadDoubleWord(esr2) & statusValid, $"{name} C/S write invalidates VPS");
                var elapsed = 20_000ul;
                if(loopback)
                {
                    RunFor(20_001);
                    elapsed += 20_001;
                    bus.WriteDoubleWord(clock, 0);
                    RunFor(150_000);
                    Equal(0, bus.ReadDoubleWord(esr2) & statusValid, "Loopback TASD pauses while its clock is gated");
                    Equal(0, bus.ReadDoubleWord(flags) & 1, "Loopback TX remains pending while gated");
                    bus.WriteDoubleWord(clock, ClockEnable);
                }
                RunFor(deadline - elapsed - 1);
                Equal(0, bus.ReadDoubleWord(esr2) & statusValid, $"{name} VPS remains clear one ns before the scan");
                RunFor(1);
                Equal(statusValid | statusInactive | 2u << 16, bus.ReadDoubleWord(esr2), $"{name} TASD scan reports the new inactive mailbox");
                Equal(0, bus.ReadDoubleWord(flags) & 1, $"{name} mailbox remains pending at TASD");
                RunFor(100_000);
                Equal(1, bus.ReadDoubleWord(flags) & 1, $"{name} mailbox completes after TASD");
            }

            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(instance.RxMuxRegister, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            can.SetHostAck(true);
            can.SetTransmitBitError(false);
            // 123#A5 in ISO FD with BRS has 16 nominal bits, a 1750 ns BRS,
            // and 13 fast bits through the end of data. There is no dynamic stuff.
            // TASD 30 crosses the 27 physical CRC bits and 750 ns CRC delimiter,
            // then reaches the deadline after the two nominal ACK bits.
            CheckFrame("External FD TX, fast CRC phase", receive: false, loopback: false, tasd: 5, deadline: 44_750);
            CheckFrame("External FD RX, back at the nominal rate", receive: true, loopback: false, tasd: 30, deadline: 60_500);
            CheckFrame("FD loopback, fast CRC phase", receive: false, loopback: true, tasd: 5, deadline: 42_750);
        }

        private static void CheckFDTransmitAbort(IMachine machine, IBusController bus)
        {
            var instance = Instances[0];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = instance.BaseAddress;
            var mcr = address + ModuleConfiguration;
            var control2 = address + 0x34;
            var status = address + 0x20;
            var flags = address + InterruptFlag2;
            var mailbox = address + Mailbox0 + 0x200 + 24; // MB33, with 16-byte payloads in the second bank.
            const uint fdEnable = 1u << 11, iso = 1u << 12, fdRegion1Size = 1u << 19;
            const uint halt = 1u << 28, codeMask = 0x0f000000;
            const uint transmitting = 1u << 6, ackError = 1u << 13, inactive = 8u << 24, txData = 0x8c010000;
            const uint mailboxFlag = 2;
            var framesSent = 0u;
            void CountFrame(CANMessageFrame _) => framesSent++;

            void Configure(bool acknowledged)
            {
                can.Reset();
                can.SetHostAck(acknowledged);
                can.SetTransmitBitError(false);
                var pinFunction = (uint)instance.RxMuxFunction << 8;
                bus.WriteDoubleWord(instance.RxMuxRegister, pinFunction);
                bus.WriteDoubleWord(instance.RxMuxRegister + 4, pinFunction);
                var frozen = (bus.ReadDoubleWord(mcr) & ~0x7fu) | fdEnable | AbortEnable | 0x3f;
                bus.WriteDoubleWord(mcr, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004);
                bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | iso);
                bus.WriteDoubleWord(address + 0xc00, fdRegion1Size);
                bus.WriteDoubleWord(address + InterruptMask2, mailboxFlag);
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
                bus.WriteDoubleWord(mcr, frozen & ~halt);
                WaitForBusIntegration();
            }

            can.FrameSent += CountFrame;
            Configure(acknowledged: true);
            bus.WriteDoubleWord(mailbox, txData);
            bus.WriteByte(mailbox + 3, 0x89);
            Equal(AbortCode, bus.ReadDoubleWord(mailbox) & codeMask, "an FD transmit can be cancelled before SOF by writing the CODE byte");
            Equal(mailboxFlag, bus.ReadDoubleWord(flags), "the cancelled FD mailbox raises its IFLAG2 bit");
            Equal(1, can.Mailbox32To47.IsSet ? 1u : 0u, "the IFLAG2 mask raises the corresponding mailbox IRQ");
            bus.WriteDoubleWord(mailbox, txData);
            Equal(AbortCode, bus.ReadDoubleWord(mailbox) & codeMask, "AEN blocks rearming until the abort flag is cleared");
            RunFor(250_000);
            Equal(0, framesSent, "the cancelled FD mailbox never transmits");
            bus.WriteDoubleWord(flags, mailboxFlag);
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "W1C clears the abort interrupt");

            bus.WriteDoubleWord(mailbox, txData);
            RunFor(3_000);
            Equal(transmitting, bus.ReadDoubleWord(status) & transmitting, "the acknowledged FD frame is on the wire");
            bus.WriteDoubleWord(mailbox, AbortCode);
            Equal(0, bus.ReadDoubleWord(flags), "an abort during transmission waits for the result");
            Equal(txData & codeMask, bus.ReadDoubleWord(mailbox) & codeMask, "the active FD mailbox keeps its transmit code");
            RunFor(250_000);
            Equal(1, framesSent, "an active FD frame that receives ACK completes");
            Equal(inactive, bus.ReadDoubleWord(mailbox) & codeMask, "successful transmission retires the abort request");
            Equal(mailboxFlag, bus.ReadDoubleWord(flags), "successful completion sets the same IFLAG2 bit");

            Configure(acknowledged: false);
            bus.WriteDoubleWord(mailbox, txData);
            RunFor(3_000);
            bus.WriteDoubleWord(mailbox, AbortCode);
            RunFor(500_000);
            Equal(ackError, bus.ReadDoubleWord(status) & ackError, "missing ACK is reported for the FD frame");
            Equal(8, bus.ReadDoubleWord(address + 0x1c) & 0xff, "the deferred abort prevents another transmit attempt");
            Equal(1, framesSent, "the failed FD frame is never delivered");
            Equal(AbortCode, bus.ReadDoubleWord(mailbox) & codeMask, "the failed FD transmission publishes the deferred abort code");
            Equal(mailboxFlag, bus.ReadDoubleWord(flags), "the deferred FD abort raises the same interrupt");
            CompleteSoftwareReset(bus, mcr, bus.ReadDoubleWord(mcr));
            Equal(0, bus.ReadDoubleWord(flags), "SOFTRST clears the deferred abort flag");
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "SOFTRST deasserts the mailbox IRQ");
            can.SetHostAck(true);
            can.FrameSent -= CountFrame;
        }

        private static void CheckFDLoopback(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var rx = address + Mailbox0;
            var tx = rx + 0x200; // MB32 starts region 1.
            var rxFlags = address + InterruptFlag1;
            var txFlags = address + InterruptFlag2;
            const uint halt = 1u << 28, loopback = 1u << 12, srxdis = 1u << 17;
            const uint freezeAck = 1u << 24, fdEnable = 1u << 11, iso = 1u << 12;
            const uint id = 0x4ab, sentinel = 0x08ed8877, rxEmpty = 4u << 24; // MB1 TX inactive.
            const uint txData = 0xcc090000; // FD, BRS, DLC 9 (12 bytes).
            const ulong duration = 116500; // 26 nominal and 129 fast bits from SOF to EOF.
            var externalFrames = 0u;
            can.FrameSent += _ => externalFrames++;
            can.Reset();
            can.SetHostAck(false);
            can.SetTransmitBitError(true);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, 0); // Disconnect TX pad.
            var frozen = bus.ReadDoubleWord(address) | fdEnable | 0x3f;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, loopback);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | iso);
            bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 32 cycles at 16 MHz.
            bus.WriteDoubleWord(address + 0xc00, 0x80080000); // FDRATE, 16-byte payloads in region 1.
            bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 8 cycles at 16 MHz.
            bus.WriteDoubleWord(address + 0x10, 0x1c000000); // Match 0x400–0x4ff.
            bus.WriteDoubleWord(address + InterruptMask1, 1);
            bus.WriteDoubleWord(address + InterruptMask2, 1);
            bus.WriteDoubleWord(rx + MailboxStride, sentinel);
            bus.WriteDoubleWord(rx + 4, 0x4ffu << 18);
            bus.WriteDoubleWord(rx, rxEmpty | (1u << 29) | (1u << 20)); // Stale ESI and RTR.
            bus.WriteDoubleWord(tx + 4, id << 18);
            for(var i = 0ul; i < 12; i += 4)
            {
                bus.WriteDoubleWord(tx + 8 + i, 0xa5a5a5a5);
            }

            var external = new CANMessageFrame(id, new byte[] { 0x77 });
            Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "LPB programming leaves CAN frozen");
            can.OnFrameReceived(external);
            Equal(0, bus.ReadDoubleWord(rxFlags) & 1, "Freeze ignores external reception");
            bus.WriteDoubleWord(address, frozen & ~halt);
            bus.WriteDoubleWord(address + 4, 0);
            Equal(loopback, bus.ReadDoubleWord(address + 4) & loopback, "LPB is protected outside Freeze");
            can.OnFrameReceived(external);
            Equal(0, bus.ReadDoubleWord(rxFlags) & 1, "Loopback ignores external reception");

            bus.WriteDoubleWord(address + 8, 0x2000);
            bus.WriteDoubleWord(tx, txData);
            RunFor(1001);
            bus.WriteDoubleWord(clock, 0);
            RunFor(duration);
            Equal(0, bus.ReadDoubleWord(rxFlags) & 1, "Clock gate suspends internal transmission");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(2999); // Four active microseconds reach the second identifier bit.
            bus.WriteDoubleWord(address + 8, 0x7000);
            RunFor(29700);
            Equal(0x700e, bus.ReadDoubleWord(address + 8), "Loopback TIMER before end of BRS");
            bus.WriteDoubleWord(clock, 0);
            RunFor(100000);
            Equal(0x700e, bus.ReadDoubleWord(address + 8), "Loopback TIMER suspends partway through BRS");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(49);
            Equal(0x700e, bus.ReadDoubleWord(address + 8), "Loopback TIMER retains the remaining 50 ns of BRS");
            RunFor(1);
            Equal(0x700f, bus.ReadDoubleWord(address + 8), "Loopback resumes at the exact mixed-bit boundary");
            RunFor(duration - 33751);
            Equal(0, can.Mailbox32To47.IsSet ? 1u : 0u, "TX IRQ stays low until EOF");
            RunFor(1);
            Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "RX IRQ asserts without an MMIO access");
            Equal(1, can.Mailbox32To47.IsSet ? 1u : 0u, "TX IRQ asserts without an MMIO access");
            const uint nvicBits = (1u << (81 - 64)) | (1u << (83 - 64));
            Equal(nvicBits, bus.ReadDoubleWord(NvicSetPending + 8) & nvicBits, "RX and TX reach the NVIC");
            Equal(0x2002, bus.ReadDoubleWord(tx) & 0xffff, "Loopback TX captures after the clock-gated header");
            Equal(0x2002, bus.ReadDoubleWord(rx) & 0xffff, "Loopback RX and TX use the same header timestamp");
            Equal(0xc2090000, bus.ReadDoubleWord(rx) & 0xffff0000, "RX retains FD, BRS and original DLC");
            Equal(id << 18, bus.ReadDoubleWord(rx + 4), "RX stores the received ID");
            Equal(0xa5a5a5a5, bus.ReadDoubleWord(rx + 8), "RX first payload word");
            Equal(0xa5a5a5a5, bus.ReadDoubleWord(rx + 12), "RX second payload word");
            Equal(sentinel, bus.ReadDoubleWord(rx + MailboxStride), "RX leaves the next mailbox intact");
            Equal(0, bus.ReadDoubleWord(address + 0x1c) & 0xff, "Loopback ignores external errors and ACK policy");
            Equal(0, externalFrames, "Loopback does not drive the external CAN interface");

            bus.WriteDoubleWord(txFlags, 1);
            bus.WriteDoubleWord(tx, txData);
            RunFor(duration + 5999);
            Equal(0, bus.ReadDoubleWord(txFlags) & 1, "The next internal frame waits for three nominal idle bits");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(txFlags) & 1, "Queued internal TX completes after intermission and frame");
            RunFor(6000);

            bus.WriteDoubleWord(address, frozen);
            Equal(freezeAck, bus.ReadDoubleWord(address) & freezeAck, "Loopback can reenter Freeze");
            bus.WriteDoubleWord(address, frozen | srxdis);
            bus.WriteDoubleWord(rxFlags, 1);
            bus.WriteDoubleWord(txFlags, 1);
            bus.WriteDoubleWord(rx, rxEmpty);
            bus.WriteDoubleWord(address, (frozen | srxdis) & ~halt);
            bus.WriteDoubleWord(tx, txData);
            RunFor(duration);
            Equal(1, bus.ReadDoubleWord(txFlags) & 1, "SRXDIS preserves internal TX completion");
            Equal(0, bus.ReadDoubleWord(rxFlags) & 1, "SRXDIS suppresses internal reception");
            RunFor(6000);

            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0);
            bus.WriteDoubleWord(address, frozen & ~halt);
            can.OnFrameReceived(new CANMessageFrame(0x500, new byte[] { 0x55 }));
            can.OnFrameReceived(new CANMessageFrame(id << 18, new byte[] { 0x55 }, extendedFormat: true));
            Equal(0, bus.ReadDoubleWord(rxFlags) & 1, "Standard mailbox rejects out-of-range and extended IDs");
            can.OnFrameReceived(external);
            Equal(1, bus.ReadDoubleWord(rxFlags) & 1, "Leaving loopback restores external RX");

            var mb0Only = frozen & ~0x7fu;
            bus.WriteDoubleWord(address, mb0Only);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | (1u << 16)); // EACEN.
            bus.WriteDoubleWord(rxFlags, 3);
            bus.WriteDoubleWord(rx, rxEmpty);
            bus.WriteDoubleWord(address, mb0Only & ~halt);
            var extendedId = (id << 18) | 0x42;
            can.OnFrameReceived(new CANMessageFrame(extendedId, new byte[] { 0x5a }, extendedFormat: true));
            Equal(0x02610000, bus.ReadDoubleWord(rx) & 0xffff0000, "EACEN follows the IDE mask and stores IDE and SRR");
            Equal(extendedId, bus.ReadDoubleWord(rx + 4), "RX retains the extended ID selected by a masked filter");

            bus.WriteDoubleWord(rxFlags, 3);
            bus.WriteDoubleWord(rx, 0);
            bus.WriteDoubleWord(rx + MailboxStride, rxEmpty);
            bus.WriteDoubleWord(rx + MailboxStride + 4, id << 18);
            can.OnFrameReceived(external);
            Equal(0, bus.ReadDoubleWord(rxFlags) & 3, "RX skips the matching mailbox beyond MAXMB");

            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 1u << 3); // LOM.
            bus.WriteDoubleWord(address, frozen & ~halt);
            bus.WriteDoubleWord(txFlags, 1);
            bus.WriteDoubleWord(tx, txData);
            RunFor(duration);
            Equal(1u << 4, bus.ReadDoubleWord(address + 0x20) & (3u << 4), "Listen-only reports passive fault confinement");
            Equal(0, bus.ReadDoubleWord(txFlags) & 1, "Listen-only does not complete TX");
            can.SetHostAck(true);
            can.SetTransmitBitError(false);
        }

        private static void CheckFDReplay(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var clock = IPCBase + 4 * instance.ClockIndex;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var timer = address + 8;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12;
            const uint standardId = 0x123, extendedId = 0x048e3456;

            const uint referenceDataTiming = 0x00000c21;

            void Configure(bool extended = false, bool isoFrames = true, bool fdEnabled = true,
                uint nominalTiming = 0x802010c2, uint? id = null, uint dataTiming = referenceDataTiming)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address + ModuleConfiguration) | (fdEnabled ? fdEnable : 0);
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
                bus.WriteDoubleWord(address + 4, 0x01320004); // Classic rate also 500 kbit/s.
                bus.WriteDoubleWord(address + 0x50, nominalTiming);
                bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | (isoFrames ? iso : 0));
                bus.WriteDoubleWord(address + 0xc00, 3u << 16); // MB0 fits 64 bytes; FDRATE is TX-only.
                bus.WriteDoubleWord(address + 0xc04, dataTiming);
                bus.WriteDoubleWord(address + 0x10, 0x1fffffff);
                var identifier = id ?? (extended ? extendedId : standardId);
                bus.WriteDoubleWord(mailbox + 4, extended ? identifier : identifier << 18);
                bus.WriteDoubleWord(mailbox, 0x04000000u | (extended ? 1u << 21 : 0));
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
                // The slowest nominal case is about 2.03 us per bit.
                WaitForBusIntegration(2_100);
            }

            void CheckNominalReplay(uint frequency, bool expected)
            {
                const uint sampleAt75Percent = 0x802010a3; // 16 Tq, prescaler 2, SJW 1 Tq.
                scu.SetFxoscBypassClockFrequency(frequency);
                bus.WriteDoubleWord(FxoscControl, 1);
                Equal(frequency, (uint)scu.SourceFrequency(3), "CAN FD uses the selected FXOSC bypass clock");
                Configure(extended: true, nominalTiming: sampleAt75Percent, id: 0x1ffc0000);
                bus.WriteDoubleWord(mailbox + 8, uint.MaxValue);
                can.QueueReplayFrame("1FFC0000##4F0");
                RunFor(220_000);
                Equal(expected ? 1u : 0u, bus.ReadDoubleWord(flags) & 1, $"FD without BRS at {frequency} Hz");
                if(expected)
                {
                    Equal(0x80210000, bus.ReadDoubleWord(mailbox) & 0xc02f0000, "RX preserves EDL, IDE, DLC and BRS clear");
                    Equal(0xf0000000, bus.ReadDoubleWord(mailbox + 8), "FD nominal-rate RX delivers the expected payload");
                }
            }

            void CheckStandardReplay(uint frequency, byte[] payload, ulong moveIn, bool expected,
                uint dataTiming = referenceDataTiming, uint nominalTiming = 0x802010c2, uint id = 0, uint minimumTimerTicks = 0,
                bool brs = true)
            {
                scu.SetFxoscBypassClockFrequency(frequency);
                bus.WriteDoubleWord(FxoscControl, 1);
                Equal(frequency, (uint)scu.SourceFrequency(3), "CAN FD uses the selected FXOSC bypass clock");
                Configure(nominalTiming: nominalTiming, id: id, dataTiming: dataTiming);
                bus.WriteDoubleWord(mailbox + 8, uint.MaxValue);
                if(minimumTimerTicks != 0)
                {
                    bus.WriteDoubleWord(timer, 0);
                }
                can.QueueReplayFrame($"{id:X3}##{(brs ? 5 : 4)}" + Convert.ToHexString(payload));
                RunFor(moveIn - 1);
                Equal(0, bus.ReadDoubleWord(flags) & 1, "CAN FD cannot reach its mailbox before the peer's move-in boundary");
                RunFor(1 + ReplayMailboxCompletionMargin);
                Equal(expected ? 1u : 0u, bus.ReadDoubleWord(flags) & 1,
                    $"FD with BRS={(brs ? 1 : 0)} at {frequency} Hz (CBT {nominalTiming:x8}, FDCBT {dataTiming:x8})");
                if(minimumTimerTicks != 0)
                {
                    var counted = bus.ReadDoubleWord(timer);
                    Equal(minimumTimerTicks, Math.Min(counted, minimumTimerTicks), "TIMER counts all received bits by mailbox publication");
                }
                if(expected)
                {
                    Equal(brs ? 0xc0000000u : 0x80000000u, bus.ReadDoubleWord(mailbox) & 0xc0000000, "RX preserves EDL and BRS");
                    Equal(payload[0] * 0x01010101u, bus.ReadDoubleWord(mailbox + 8), "CAN FD RX delivers the expected payload");
                }
                RunFor(6000);
            }

            Configure();
            bus.WriteDoubleWord(timer, 0x5000);
            can.QueueReplayFrame("123##5A5");
            RunFor(35749);
            Equal(0x5011, bus.ReadDoubleWord(timer), "FD replay counts through the start of mixed BRS");
            RunFor(501);
            Equal(0x5013, bus.ReadDoubleWord(timer), "FD replay TIMER counts BRS and the first fast bit");
            RunFor(38249);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "FD replay remains pending before EOF");
            RunFor(2000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "FD replay remains pending before move-in");
            RunFor(1 + ReplayMailboxCompletionMargin);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "FD replay moves in during nominal-rate intermission");
            Equal(0xc2015003, bus.ReadDoubleWord(mailbox), "RX preserves EDL, BRS, DLC and the header timestamp");
            Equal(0xa5000000, bus.ReadDoubleWord(mailbox + 8), "FD replay delivers the expected payload");
            RunFor(6000);

            Configure(extended: true);
            can.QueueReplayFrame($"048E3456##7{new string('A', 126)}5A");
            RunFor(400000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "Maximum extended FD replay reaches the mailbox");
            Equal(0xe26f0000, bus.ReadDoubleWord(mailbox) & 0xffff0000, "FD replay preserves ESI, BRS, IDE, SRR and DLC 15");
            Equal(extendedId, bus.ReadDoubleWord(mailbox + 4), "FD replay preserves the extended identifier");
            Equal(0xaaaaaa5a, bus.ReadDoubleWord(mailbox + 68), "FD replay delivers its last payload word");

            Configure(isoFrames: false);
            can.QueueReplayFrame("123##5A5");
            RunFor(200000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Non-ISO mode rejects the ISO FD replay");

            Configure(fdEnabled: false);
            can.QueueReplayFrame("123##5A5");
            RunFor(200000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "FDEN clear rejects the FD replay");

            Configure(dataTiming: 0x00100c21);
            can.QueueReplayFrame("123##1A5");
            RunFor(200000);
            Equal(0, bus.ReadDoubleWord(flags) & 1, "Incompatible fast bitrate rejects switched FD");
            can.QueueReplayFrame("123##4A5");
            RunFor(140000 + ReplayMailboxCompletionMargin);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "FD without BRS arrives using the nominal clock alone");
            Equal(0x82010000, bus.ReadDoubleWord(mailbox) & 0xffff0000, "RX preserves FD status with BRS clear");
            RunFor(6000);

            CheckNominalReplay(16_000_000, expected: true);
            CheckNominalReplay(24_000_000, expected: false);
            // The FDF-to-res edge arrives early by more than SJW. A clipped correction misreads subsequent bits.
            CheckNominalReplay(15_775_000, expected: true);
            // Without BRS this frame has 678 nominal bits through EOF and no complete idle bit before SOF.
            CheckStandardReplay(15_920_000, new byte[64], 1_360_000, expected: true, id: standardId, minimumTimerTicks: 678, brs: false);

            var zeroes = new byte[12];
            CheckStandardReplay(15_920_000, zeroes, 134_000, expected: true);
            CheckStandardReplay(16_080_000, zeroes, 134_000, expected: true);
            var pattern = new byte[64];
            Array.Fill(pattern, (byte)0x07);
            // The same skew and payload require a larger correction during the data phase only.
            CheckStandardReplay(15_772_800, pattern, 367_000, expected: false);
            // This frame has 642 bits through EOF. The initial 2 µs slot is shorter than the receiver's nominal bit.
            CheckStandardReplay(15_772_800, pattern, 367_000, expected: true, dataTiming: 0x00010c21, minimumTimerTicks: 642);

            var oneByte = new byte[1];
            CheckStandardReplay(16_000_000, oneByte, 77_000, expected: true, id: standardId);
            // Both rates match, but sampling BRS at 93.75% reads the peer's next dominant ESI bit.
            CheckStandardReplay(16_000_000, oneByte, 77_000, expected: false, nominalTiming: 0x80201ca0, id: standardId);
            // The nominal clock matches; a 19-cycle data period now needs the separately programmed data SJW.
            CheckStandardReplay(40_000_000, oneByte, 77_000, expected: false,
                dataTiming: 0x00002084, nominalTiming: 0x808010c2, id: standardId);
            CheckStandardReplay(40_000_000, oneByte, 77_000, expected: true,
                dataTiming: 0x00022084, nominalTiming: 0x808010c2, id: standardId);
            scu.SetFxoscBypassClockFrequency(16_000_000);
            StartFxosc(bus);

            const uint receiving = 1u << 3;
            // Gate during data, then between EOF (75 us) and mailbox move-in (77 us).
            foreach(var gateAt in new ulong[] { 36_500, 76_000 })
            {
                Configure();
                bus.WriteDoubleWord(address + InterruptMask1, 1);
                bus.WriteDoubleWord(mailbox + 8, uint.MaxValue);
                can.QueueReplayFrame("123##5A5");
                can.QueueReplayFrame("123##15A");
                RunFor(gateAt);
                Equal(gateAt < 75_000 ? receiving : 0u, bus.ReadDoubleWord(address + 0x20) & receiving,
                    "FD replay releases RX at EOF before mailbox move-in");
                bus.WriteDoubleWord(clock, 0);
                RunFor(500);
                bus.WriteDoubleWord(clock, ClockEnable);
                Equal(0, bus.ReadDoubleWord(address + 0x20) & receiving, "Restoring the clock does not revive RX");
                RunFor(80_000 - gateAt - 500);
                Equal(0, bus.ReadDoubleWord(flags) & 1, "The interrupted frame cannot publish a mailbox flag");
                Equal(uint.MaxValue, bus.ReadDoubleWord(mailbox + 8), "The interrupted frame leaves mailbox data untouched");
                Equal(0, can.Mailbox0To15.IsSet ? 1u : 0u, "The interrupted frame raises no IRQ");
                RunFor(4_000);
                Equal(receiving, bus.ReadDoubleWord(address + 0x20) & receiving, "The queued frame starts after intermission");
                RunFor(100_000);
                Equal(1, bus.ReadDoubleWord(flags) & 1, "The queued FD replay reaches MB0");
                Equal(1, can.Mailbox0To15.IsSet ? 1u : 0u, "The queued frame raises the enabled IRQ");
                Equal(0x5a000000, bus.ReadDoubleWord(mailbox + 8), "Only the second frame supplies the received payload");
                Equal(2u << 24, bus.ReadDoubleWord(mailbox) & (0xfu << 24), "MB0 is full without overrun");
            }

            foreach(var malformed in new[] { "123##", "123##8A5", "123##1ABC", "123##1" + new string('A', 18), "123##1R" })
            {
                var rejected = false;
                try
                {
                    can.QueueReplayFrame(malformed);
                }
                catch(RecoverableException)
                {
                    rejected = true;
                }
                Equal(1, rejected ? 1u : 0u, $"FD replay rejects malformed token {malformed}");
            }

            Configure(fdEnabled: false);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, (uint)instance.RxMuxFunction << 8);
            bus.WriteDoubleWord(mailbox + 8, 0xa5000000);
            bus.WriteDoubleWord(mailbox, 0x0c010000);
            can.QueueReplayFrame("123##5A5");
            RunFor(37999);
            Equal(0, bus.ReadDoubleWord(address + 0x1c) & 0xff, "Classic TX sees no error before the first recessive bit after FDF");
            RunFor(1);
            Equal(8, bus.ReadDoubleWord(address + 0x1c) & 0xff, "Classic TX sees the FD source's active error flag");
            RunFor(160000);
            Equal(1, bus.ReadDoubleWord(flags) & 1, "Classic TX retries successfully after the mixed-format collision");
        }

        private static void CheckReceiveMailboxLock(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var timer = address + 8;
            var flags = address + InterruptFlag1;
            var first = address + Mailbox0 + 2 * MailboxStride;
            var last = address + Mailbox0 + 5 * MailboxStride;
            var other = address + Mailbox0 + 6 * MailboxStride;
            const uint halt = 1u << 28, queue = 1u << 16, empty = 4u << 24, codeMask = 0xfu << 24;
            const uint full = 2u << 24, overrun = 6u << 24, firstFlag = 1u << 2, lastFlag = 1u << 5, otherFlag = 1u << 6;
            const uint id = 0x321, otherId = 0x322;

            void Receive(byte data, uint frameId = id) => can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { data }));
            void CheckData(uint expected, ulong mailbox, string description) => Equal(expected, bus.ReadDoubleWord(mailbox + 8) >> 24, description);

            can.Reset();
            var frozen = bus.ReadDoubleWord(address);
            for(var mailbox = 0u; mailbox < 8; mailbox++)
            {
                bus.WriteDoubleWord(address + Mailbox0 + mailbox * MailboxStride, 0);
            }
            bus.WriteDoubleWord(address, frozen | queue);
            bus.WriteDoubleWord(address + InterruptMask1, firstFlag | lastFlag | otherFlag);
            bus.WriteDoubleWord(address + ReceiveIndividualMask + 2 * 4, 0x1ffc0000);
            bus.WriteDoubleWord(address + ReceiveIndividualMask + 5 * 4, 0x1ffc0000);
            bus.WriteDoubleWord(address + ReceiveIndividualMask + 6 * 4, 0x1ffc0000);
            bus.WriteDoubleWord(first + 4, id << 18);
            bus.WriteDoubleWord(last + 4, id << 18);
            bus.WriteDoubleWord(other + 4, otherId << 18);
            bus.WriteDoubleWord(first, empty);
            bus.WriteDoubleWord(last, empty);
            bus.WriteDoubleWord(other, empty);
            bus.WriteDoubleWord(address, (frozen | queue) & ~halt);

            Receive(0x11);
            Receive(0x22);
            CheckData(0x22, last, "IRMQ selects the next free mailbox");
            Receive(0x33);
            CheckData(0x11, first, "IRMQ preserves the first occupied mailbox");
            CheckData(0x33, last, "IRMQ overwrites the last occupied mailbox");
            Equal(overrun, bus.ReadDoubleWord(last) & codeMask, "Reading OVERRUN locks the mailbox");
            bus.WriteDoubleWord(flags, firstFlag | lastFlag);
            Receive(0x44);
            Receive(0x55);
            CheckData(0x33, last, "Two pending arrivals leave locked data stable");
            Equal(overrun, bus.ReadDoubleWord(last) & codeMask, "Rereading the same C/S retains the lock");
            bus.WriteDoubleWord(other, empty);
            Receive(0x66, otherId);
            Equal(otherFlag, bus.ReadDoubleWord(flags) & (lastFlag | otherFlag), "Unrelated C/S write and RX leave the original pending move in place");
            CheckData(0x66, other, "Another mailbox can receive while the first is locked");
            bus.ReadDoubleWord(other);
            Equal(lastFlag, bus.ReadDoubleWord(flags) & lastFlag, "Reading a different C/S releases the pending move and raises IFLAG");
            CheckData(0x55, last, "Unlock publishes the newest pending frame");

            Equal(full, bus.ReadDoubleWord(last) & codeMask, "Publishing after service changes OVERRUN to FULL");
            bus.WriteDoubleWord(flags, lastFlag | otherFlag);
            bus.WriteDoubleWord(timer, 0x1234);
            Receive(0x77);
            bus.WriteDoubleWord(timer, 0x5678);
            Equal(0, bus.ReadDoubleWord(flags) & lastFlag, "TIMER write does not unlock");
            CheckData(0x55, last, "Pending reception preserves the visible payload");
            Equal(0x5678, bus.ReadDoubleWord(timer), "TIMER read unlocks and returns the live count");
            Equal(lastFlag, bus.ReadDoubleWord(flags) & lastFlag, "A deferred frame raises a new RX flag after W1C");
            Equal(full | 0x1234, bus.ReadDoubleWord(last) & (codeMask | 0xffff), "Deferred move preserves the original reception timestamp");
            CheckData(0x77, last, "TIMER read publishes pending data");

            bus.WriteDoubleWord(flags, lastFlag);
            Receive(0x88);
            bus.WriteDoubleWord(last, empty);
            bus.ReadDoubleWord(timer);
            Equal(0, bus.ReadDoubleWord(flags) & lastFlag, "Writing the locked C/S cancels the pending move");
            Receive(0x99);
            CheckData(0x99, last, "An explicitly rearmed mailbox receives normally");

            bus.ReadDoubleWord(first);
            bus.ReadDoubleWord(timer);
            Receive(0xaa);
            CheckData(0xaa, first, "A serviced FULL mailbox is first free for IRMQ");
            Equal(full, bus.ReadDoubleWord(first) & codeMask, "Serviced FULL is replaced without overrun");
            bus.ReadDoubleWord(timer);

            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(first, empty);
            bus.WriteDoubleWord(last, empty);
            bus.WriteDoubleWord(flags, firstFlag | lastFlag);
            bus.WriteDoubleWord(address, frozen & ~halt);
            Equal(empty, bus.ReadDoubleWord(first) & codeMask, "Compatibility mode can lock an EMPTY mailbox");
            Receive(0xbb);
            Equal(0, bus.ReadDoubleWord(flags) & (firstFlag | lastFlag), "Legacy matching retains the locked first mailbox as the target");
            bus.ReadDoubleWord(address + Mailbox0); // Inactive C/S also releases the lock.
            CheckData(0xbb, first, "Inactive mailbox C/S unlocks the previous mailbox");
            Receive(0xcc);
            Equal(overrun, bus.ReadDoubleWord(first) & codeMask, "Legacy matching overwrites the first unserviced mailbox");
            Equal(empty, bus.ReadDoubleWord(last) & codeMask, "Legacy matching leaves the later empty mailbox untouched");
        }

        private static void CheckLegacyFifoCPU(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var fifo = address + Mailbox0;
            var mailbox = fifo + 8 * MailboxStride;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, rfen = 1u << 29, irmq = 1u << 16, mrp = 1u << 18;
            const uint available = 1u << 5, mailboxFlag = 1u << 8, id = 0x321;

            void Receive(uint frameId, byte data) => can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { data }));
            can.Reset();
            var frozen = bus.ReadDoubleWord(address) | rfen | irmq;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | mrp);
            bus.WriteDoubleWord(address + 4, 1u << 5); // TSYN.
            bus.WriteDoubleWord(address + LegacyFilter0, id << 19);
            for(var index = 0ul; index < 8; index++)
            {
                bus.WriteDoubleWord(address + ReceiveIndividualMask + index * 4, uint.MaxValue);
            }
            bus.WriteDoubleWord(address + ReceiveIndividualMask + 8 * 4, 0x7fcu << 18);
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox, 4u << 24);
            bus.WriteDoubleWord(address, frozen & ~halt);

            bus.WriteDoubleWord(address + 8, 0x4567);
            Receive(id, 0x11);
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & (available | mailboxFlag), "MRP picks the free matching mailbox first");
            Equal(0, bus.ReadDoubleWord(address + 8), "TSYN resets TIMER on the first mailbox after the FIFO reservation");
            RunFor(1);
            bus.WriteDoubleWord(address + 8, 0x6789);
            Receive(id, 0x22);
            bus.WriteDoubleWord(address + 8, 0x679a);
            Receive(id, 0x33);
            const uint idam = 3u << 8;
            bus.WriteDoubleWord(address, (frozen & ~(halt | rfen)) | idam);
            Equal(rfen, bus.ReadDoubleWord(address) & (rfen | idam), "RFEN and IDAM writes require Freeze");
            Equal(0x679a, bus.ReadDoubleWord(address + 8), "TSYN leaves TIMER alone on FIFO reception");
            Equal(0x6789, bus.ReadDoubleWord(fifo) & 0xffff, "The FIFO head retains its own timestamp");
            Equal(0x22000000, bus.ReadDoubleWord(fifo + 8), "An occupied mailbox leaves the matching frames in the FIFO");
            bus.ReadDoubleWord(fifo + 12);
            Equal(0x22000000, bus.ReadDoubleWord(fifo + 8), "CPU read of the last FIFO word does not acknowledge the entry");

            bus.WriteDoubleWord(flags, available);
            Equal(available, bus.ReadDoubleWord(flags) & available, "FIFO flag reasserts when another CPU entry is available");
            Equal(0x679a, bus.ReadDoubleWord(fifo) & 0xffff, "The next FIFO entry retains a different timestamp");
            Equal(0x33000000, bus.ReadDoubleWord(fifo + 8), "CPU W1C advances to the second FIFO entry");
            bus.WriteDoubleWord(flags, available);
            Equal(0, bus.ReadDoubleWord(flags) & available, "CPU W1C consumes a one-byte entry without a last-word read");

            bus.ReadDoubleWord(mailbox);
            bus.WriteDoubleWord(flags, mailboxFlag);
            Receive(0x322, 0x44); // Only the mailbox matches this ID.
            Receive(id, 0x55);
            bus.ReadDoubleWord(fifo);
            bus.WriteDoubleWord(flags, available);
            Equal(0, bus.ReadDoubleWord(flags) & (available | mailboxFlag), "FIFO service leaves the ordinary mailbox locked");
            Equal(0x11000000, bus.ReadDoubleWord(mailbox + 8), "Locked mailbox retains old data while the FIFO is serviced");
            bus.ReadDoubleWord(address + 8);
            Equal(mailboxFlag, bus.ReadDoubleWord(flags) & mailboxFlag, "TIMER releases the pending mailbox frame after FIFO activity");
            Equal(0x44000000, bus.ReadDoubleWord(mailbox + 8), "FIFO activity does not clobber a pending mailbox frame");
        }

        private static void CheckLegacyFifoFilterMasks(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var flags = address + InterruptFlag1;
            const uint halt = 1u << 28, fifoEnable = 1u << 29, individualMasking = 1u << 16;
            const uint available = 1u << 5;

            void Configure(uint mode, uint globalMask, uint filter1, uint filter2 = uint.MaxValue, bool individual = false)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address + ModuleConfiguration) | fifoEnable | mode << 8;
                if(individual)
                {
                    frozen |= individualMasking;
                }
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen);
                bus.WriteDoubleWord(address + 0x34, 0); // FIFO first, eight filter words.
                bus.WriteDoubleWord(address + LegacyFifoMask, globalMask);
                for(var index = 0ul; index < 8; index++)
                {
                    bus.WriteDoubleWord(address + LegacyFilter0 + index * 4, uint.MaxValue);
                    bus.WriteDoubleWord(address + ReceiveIndividualMask + index * 4, uint.MaxValue);
                }
                bus.WriteDoubleWord(address + LegacyFilter0 + 4, filter1);
                bus.WriteDoubleWord(address + LegacyFilter0 + 8, filter2);
                bus.WriteDoubleWord(address + ReceiveIndividualMask + 4, ~(0xfu << 19));
                Equal(globalMask, bus.ReadDoubleWord(address + LegacyFifoMask), "Legacy FIFO global mask readback");
                Equal(filter1, bus.ReadDoubleWord(address + LegacyFilter0 + 4), "Legacy FIFO filter RAM readback");
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
                Equal(frozen & 0x2001037f, bus.ReadDoubleWord(address + ModuleConfiguration) & 0x2101037f,
                    "Legacy FIFO filter configuration leaves Freeze");
            }

            void Receive(uint id, bool remote = false) => can.OnFrameReceived(new CANMessageFrame(id, new byte[1], remoteFrame: remote));

            void CheckHit(uint hit, string description)
            {
                Equal(available, bus.ReadDoubleWord(flags) & available, description);
                Equal(hit, bus.ReadDoubleWord(address + 0x4c), $"{description} IDHIT");
                bus.WriteDoubleWord(flags, available);
            }

            Configure(0, ~(0xfu << 19), 0x120u << 19, 0x120u << 19);
            Receive(0x130);
            Receive(0x123, remote: true);
            Equal(0, bus.ReadDoubleWord(flags) & available, "Format A mask keeps the high ID bits and RTR significant");
            Receive(0x123);
            CheckHit(1, "Format A global mask ignores four low ID bits and selects the lowest match");

            Configure(0, uint.MaxValue, 0x480u << 19, 0x580u << 19, individual: true);
            Receive(0x487);
            CheckHit(1, "Format A uses its corresponding RXIMR entry");
            Receive(0x587);
            Equal(0, bus.ReadDoubleWord(flags) & available, "The RXIMR mask applies only to its own filter element");
            Receive(0x580);
            CheckHit(2, "The exact second ID still reaches its own element");

            can.Reset();
            var rffn8 = bus.ReadDoubleWord(address + ModuleConfiguration) | fifoEnable | individualMasking | 0x3f;
            bus.WriteDoubleWord(address + ModuleConfiguration, rffn8);
            bus.WriteDoubleWord(address + 0x34, 8u << 24); // FIFO first, 72 filter words.
            bus.WriteDoubleWord(address + LegacyFifoMask, uint.MaxValue);
            for(var index = 0ul; index < 72; index++)
            {
                bus.WriteDoubleWord(address + LegacyFilter0 + index * 4, uint.MaxValue);
            }
            for(var index = 0ul; index < 24; index++)
            {
                bus.WriteDoubleWord(address + ReceiveIndividualMask + index * 4, uint.MaxValue);
            }
            bus.WriteDoubleWord(address + LegacyFilter0 + 23 * 4, 0x560u << 19);
            bus.WriteDoubleWord(address + LegacyFilter0 + 24 * 4, 0x641u << 19);
            bus.WriteDoubleWord(address + LegacyFilter0 + 70 * 4, 0x693u << 19);
            bus.WriteDoubleWord(address + ReceiveIndividualMask + 23 * 4, ~(0xfu << 19));
            bus.WriteDoubleWord(address + ReceiveIndividualMask + 24 * 4, 0); // Application mailbox mask.
            bus.WriteDoubleWord(address + ModuleConfiguration, rffn8 & ~halt);
            Receive(0x567);
            CheckHit(23, "RFFN=8 gives filter 23 an individual mask");
            Receive(0x640);
            Equal(0, bus.ReadDoubleWord(flags) & available, "Filter 24 uses RXFGMASK at the application mailbox boundary");
            Receive(0x641);
            CheckHit(24, "Filter 24 still accepts the exact ID with RXFGMASK");
            Receive(0x693);
            CheckHit(70, "RXFGMASK applies to filter elements after the last RXIMR register");
            var fewerMailboxes = (rffn8 & ~0x7fu) | 15;
            bus.WriteDoubleWord(address + ModuleConfiguration, fewerMailboxes);
            bus.WriteDoubleWord(address + ModuleConfiguration, fewerMailboxes & ~halt);
            Receive(0x693);
            Equal(0, bus.ReadDoubleWord(flags) & available, "Filters beyond the configured mailbox RAM are inactive");

            Configure(1, 0xfffffff0, (0x555u << 19) | (0x222u << 3));
            Receive(0x223);
            CheckHit(3, "Format B applies the lower-half mask and reports the second filter within its element");

            Configure(2, 0xfffffff0, 0xabccdd70);
            Receive(0x3ad);
            CheckHit(7, "Format C applies the last byte's mask and reports the fourth filter within its element");

            Configure(3, 0, 0);
            Receive(0x123);
            Equal(0, bus.ReadDoubleWord(flags) & available, "Format D rejects frames with any filter mask");
            can.Reset();
        }

        private static void CheckReplayTimestamps(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var address = Instances[0].BaseAddress;
            var timer = address + 8;
            var mailbox = address + Mailbox0;
            const uint halt = 1u << 28;

            void ConfigureReceiver()
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(address + ModuleConfiguration);
                bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s at 16 MHz.
                bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(mailbox, 4u << 24);
                bus.WriteDoubleWord(address + ModuleConfiguration, frozen & ~halt);
                WaitForBusIntegration();
            }

            foreach(var frame in new[] { "123#", "123#0102030405060708" })
            {
                ConfigureReceiver();
                bus.WriteDoubleWord(timer, 0xfffd);
                can.QueueReplayFrame(frame);
                RunFor(6000); // Two microseconds of arbitration plus two nominal bit periods.
                Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, $"{frame} is still in flight at capture");
                bus.WriteDoubleWord(timer, 0x8a00);
                RunFor(300000);
                Equal(1, bus.ReadDoubleWord(address + InterruptFlag1) & 1, $"{frame} is published on completion");
                Equal(0, bus.ReadDoubleWord(mailbox) & 0xffff, $"{frame} retains its wrapped header timestamp");
            }

            can.QueueReplayFrame("123#A5");
            RunFor(6000);
            ConfigureReceiver(); // Reset after capture and before EOF.
            RunFor(300000);
            Equal(0, bus.ReadDoubleWord(address + InterruptFlag1) & 1, "Reset drops the in-flight RX at EOF");
            can.QueueReplayFrame("123#5A");
            RunFor(300000);
            Equal(0x5a, bus.ReadDoubleWord(mailbox + 8) >> 24, "RX resumes with the next frame after reset");
        }

        private static void CheckExternalTimerTimestamps(IMachine machine, IBusController bus)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var instance = Instances[0];
            var address = instance.BaseAddress;
            var mailbox = address + Mailbox0;
            var flags = address + InterruptFlag1;
            var timer = address + 8;
            const uint halt = 1u << 28, externalTick = 1u << 15, disableSelfReception = 1u << 17;
            const uint identifier = 0x123, rxEmpty = 4u << 24, txOneByte = 0x0c010000;

            can.Reset();
            can.SetHostAck(true);
            bus.WriteDoubleWord(IPCBase + 4 * instance.ClockIndex, ClockEnable);
            var pinFunction = (uint)instance.RxMuxFunction << 8;
            bus.WriteDoubleWord(instance.RxMuxRegister, pinFunction);
            bus.WriteDoubleWord(instance.RxMuxRegister + 4, pinFunction);
            var frozen = bus.ReadDoubleWord(address) | disableSelfReception;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01320004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | externalTick);
            bus.WriteDoubleWord(address + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, identifier << 18);
            bus.WriteDoubleWord(mailbox, rxEmpty);
            bus.WriteDoubleWord(address, frozen & ~halt);
            WaitForBusIntegration();

            bus.WriteDoubleWord(timer, 0x1234);
            can.QueueReplayFrame("123#A5");
            CheckCapture(0x1235, "RX");
            Equal(0xa5, bus.ReadDoubleWord(mailbox + 8) >> 24, "External timer RX delivers the replay payload");

            bus.ReadDoubleWord(timer); // Unlock the RX mailbox before reusing it for TX.
            bus.WriteDoubleWord(flags, 1);
            bus.WriteDoubleWord(mailbox + 8, 0x5a000000);
            bus.WriteDoubleWord(mailbox, txOneByte);
            CheckCapture(0x1237, "TX");
            can.Reset();

            void CheckCapture(uint expected, string direction)
            {
                RunFor(3_000); // After SOF and before the identifier timestamp sample.
                can.ExternalTimerTick();
                RunFor(4_000);
                can.ExternalTimerTick();
                Equal(0, bus.ReadDoubleWord(flags) & 1, $"External timer {direction} is still on the wire");
                RunFor(300_000);
                Equal(1, bus.ReadDoubleWord(flags) & 1, $"External timer {direction} completes");
                Equal(expected, bus.ReadDoubleWord(mailbox) & 0xffff, $"External timer {direction} captures the header count");
                Equal(expected + 1, bus.ReadDoubleWord(timer), $"External timer {direction} counts both ticks without advancing per bit");
            }
        }

        private static void CheckMailboxIRQ(IBusController bus, ulong address, uint mailbox, int irq, string description)
        {
            var interruptMask = mailbox < 32 ? InterruptMask1 : InterruptMask2;
            var interruptFlag = mailbox < 32 ? InterruptFlag1 : InterruptFlag2;
            var mailboxBit = 1u << (int)(mailbox % 32);
            var irqOffset = 4 * (ulong)(irq / 32);
            var irqBit = 1u << (irq % 32);
            bus.WriteDoubleWord(address + interruptMask, mailboxBit);
            bus.WriteDoubleWord(address + Mailbox0 + mailbox * MailboxStride, AbortCode);
            Equal(mailboxBit, bus.ReadDoubleWord(address + interruptFlag), $"{description} sets its pending flag");
            Equal(irqBit, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqBit, $"{description} reaches NVIC IRQ {irq}");
            bus.WriteDoubleWord(address + interruptFlag, mailboxBit);
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqBit);
            Equal(0, bus.ReadDoubleWord(address + interruptFlag), $"{description} flag clears");
            Equal(0, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqBit, $"{description} NVIC IRQ clears");
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const ulong ModuleConfiguration = 0, Mailbox0 = 0x80, ReceiveIndividualMask = 0x880;
        private const ulong InterruptMask1 = 0x28, InterruptMask2 = 0x24, InterruptFlag1 = 0x30, InterruptFlag2 = 0x2c;
        private const ulong ReplayMailboxCompletionMargin = 100;
        private const ulong NvicSetPending = 0xe000e200, NvicClearPending = 0xe000e280;
        private const uint WfiResult = 0x20000600, BeforeWFI = 0x1234, AfterWFI = 0x55;
        private const long EnhancedFifoControl = 0xc0c;
        private const ulong LegacyFilter0 = 0xe0;
        private const ulong LegacyFifoMask = 0x48;
        private const ulong IPCBase = 0x4007d000;
        private const ulong FxoscControl = 0x4007c018, FxoscStartupNanoseconds = 500_000;
        private const uint FxoscEnableInActive = 0x1811;
        private const uint ClockEnable = 1;
        private const uint AbortEnable = 1u << 12, AbortCode = 9u << 24, MailboxStride = 16, MaskPattern = 0xa5a55a5a;
        private static readonly (ulong BaseAddress, int WarningIRQ, uint Mailboxes,
            ulong RxMuxRegister, byte RxMuxFunction, byte DMARequest, uint ClockIndex, string RxPort, int RxPin)[] Instances =
        {
            (0x40030000, 78, 64, 0x40016010, 5, 54, 48, "gpioe", 4),
            (0x40034000, 85, 64, 0x40014018, 3, 55, 52, "gpioc", 6),
            (0x40038000, 92, 64, 0x40014040, 3, 56, 56, "gpioc", 16),
            (0x4003c000, 171, 32, 0x40014000, 4, 57, 60, "gpioc", 0),
            (0x4003d000, 178, 32, 0x40014020, 5, 58, 61, "gpioc", 8),
            (0x4003e000, 185, 32, 0x40015008, 5, 60, 62, "gpiod", 2),
        };
    }
}
