using System;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANSnapshotTests
    {
        public static void CheckYuntuFlexCANReceiveMailboxBusySnapshot(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong canBase = 0x40030000, control = canBase + 4, mask = canBase + 0x10;
            const ulong status = canBase + 0x20, interruptMask = canBase + 0x28, flags = canBase + 0x30;
            const ulong mailbox = canBase + 0x80, mailboxId = mailbox + 4, mailboxData = mailbox + 8;
            const ulong fxosc = 0x4007c018, canClock = 0x4007d000 + 4 * 48, rxMux = 0x40016010;
            const uint halt = 1u << 28, codeMask = 0xfu << 24, busy = 1u << 24, empty = 4u << 24, full = 2u << 24;
            const uint mailboxFlag = 1, idle = 1u << 7, oldData = 0x5a000000, newData = 0xa5000000;
            const ulong moveInStart = 112_000; // 500 kbit/s replay reaches the second bit of intermission.
            const ulong moveInDuration = 21, elapsedBeforeSave = 10; // One 48 MHz host cycle, rounded to nanoseconds.
            const ulong can1 = 0x40034000, txMailbox = can1 + 0x80, txFlags = can1 + 0x30;
            const ulong txClock = 0x4007d000 + 4 * 52, txMux = 0x4001401c, portCInput = 0x40011210;
            const uint txPin = 1u << 7;
            const ulong txElapsed = 3_000, firstRise = 8_000, txComplete = 110_000;

            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            bus.WriteDoubleWord(canClock, 1);
            bus.WriteDoubleWord(fxosc, 0x1811);
            RunFor(500_000);
            bus.WriteDoubleWord(rxMux, 5u << 8);
            bus.WriteDoubleWord(control, 0x01320004);
            bus.WriteDoubleWord(mask, 0x1ffc0000);
            bus.WriteDoubleWord(interruptMask, mailboxFlag);
            bus.WriteDoubleWord(mailboxId, 0x123u << 18);
            bus.WriteDoubleWord(mailboxData, oldData);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(canBase, bus.ReadDoubleWord(canBase) & ~halt);
            bus.WriteDoubleWord(txClock, 1);
            bus.WriteDoubleWord(txMux, (3u << 8) | 3); // PC7 ALT3 with a pull-up distinguishes dominant from released.
            bus.WriteDoubleWord(can1 + 4, 0x01320004);
            bus.WriteDoubleWord(can1, bus.ReadDoubleWord(can1) & ~halt);
            RunFor(22_000); // Eleven nominal bus bits for integration.

            can.QueueReplayFrame("123#A5");
            RunFor(moveInStart + elapsedBeforeSave - txElapsed);
            bus.WriteDoubleWord(txMailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(txMailbox + 8, newData);
            bus.WriteDoubleWord(txMailbox, 0x0c010000); // TX DATA, DLC 1.
            RunFor(txElapsed);
            Equal(0, bus.ReadDoubleWord(portCInput) & txPin, "CAN1 drives dominant SOF before save");
            CheckMoveInPending(bus, can);

            var manager = EmulationManager.Instance;
            if(!manager.CurrentEmulation.TryGetMachineName(machine, out var machineName))
            {
                throw new RecoverableException("FlexCAN snapshot test machine has no name");
            }
            var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-flexcan-busy-{Guid.NewGuid():N}.save");
            try
            {
                manager.Save(snapshot);
                manager.Load(snapshot);
                if(!manager.CurrentEmulation.TryGetMachineByName(machineName, out var restored))
                {
                    throw new RecoverableException("FlexCAN test machine is absent from the snapshot");
                }

                var restoredBus = restored.SystemBus;
                var restoredCAN = (YuntuFlexCAN)restored["sysbus.can0"];
                CheckMoveInPending(restoredBus, restoredCAN);
                Equal(0, restoredBus.ReadDoubleWord(portCInput) & txPin, "CAN1 restores dominant SOF");
                uint sent = 0;
                ((YuntuFlexCAN)restored["sysbus.can1"]).FrameSent += frame =>
                {
                    sent++;
                    Equal(0x123, frame.Id, "Restored CAN1 identifier");
                    Equal(0xa5, frame.Data[0], "Restored CAN1 payload");
                };

                uint interruptAssertions = 0;
                restoredCAN.Mailbox0To15.AddStateChangedHook(asserted =>
                {
                    if(asserted)
                    {
                        interruptAssertions++;
                    }
                });
                RunFor(moveInDuration - elapsedBeforeSave - 1);
                CheckMoveInPending(restoredBus, restoredCAN);
                RunFor(1);
                Equal(full, restoredBus.ReadDoubleWord(mailbox) & codeMask, "The restored move-in completes at its original deadline");
                Equal(0x123u << 18, restoredBus.ReadDoubleWord(mailboxId), "The restored move-in publishes its identifier");
                Equal(newData, restoredBus.ReadDoubleWord(mailboxData), "The restored move-in publishes its payload");
                Equal(mailboxFlag, restoredBus.ReadDoubleWord(flags) & mailboxFlag, "The restored move-in sets IFLAG");
                Equal(1, interruptAssertions, "The restored move-in asserts the mailbox IRQ");

                restoredBus.WriteDoubleWord(flags, mailboxFlag);
                Equal(0, restoredCAN.Mailbox0To15.IsSet ? 1u : 0u, "Clearing IFLAG deasserts the mailbox IRQ");
                // Arbitration, SOF and the first two identifier bits each last 2 us.
                RunFor(firstRise - txElapsed - (moveInDuration - elapsedBeforeSave) - 1);
                Equal(0, restoredBus.ReadDoubleWord(portCInput) & txPin, "CAN1 stays dominant until ID8");
                RunFor(1);
                Equal(txPin, restoredBus.ReadDoubleWord(portCInput) & txPin, "CAN1 rises at the original ID8 boundary");
                Equal(idle, restoredBus.ReadDoubleWord(status) & idle, "The restored replay leaves intermission");
                RunFor(txComplete - firstRise - 1);
                Equal(0, sent, "CAN1 does not publish before EOF");
                Equal(0, restoredBus.ReadDoubleWord(txFlags) & mailboxFlag, "CAN1 IFLAG waits for EOF");
                RunFor(1);
                Equal(1, sent, "CAN1 completes at the original EOF");
                Equal(mailboxFlag, restoredBus.ReadDoubleWord(txFlags) & mailboxFlag, "CAN1 publishes IFLAG at EOF");
                restoredBus.WriteDoubleWord(txFlags, mailboxFlag);
                RunFor(8_000);
                Equal(1, sent, "CAN1 sends the restored frame only once");
                Equal(0, restoredBus.ReadDoubleWord(txFlags) & mailboxFlag, "CAN1 does not republish IFLAG");
                Equal(0, restoredBus.ReadDoubleWord(flags) & mailboxFlag, "The replay does not publish the mailbox twice");
                Equal(1, interruptAssertions, "The mailbox IRQ asserts exactly once after restore");
            }
            finally
            {
                File.Delete(snapshot);
            }

            Console.WriteLine("IPK FlexCAN mailbox BUSY snapshot checked");
            Environment.ExitCode = 0;

            void CheckMoveInPending(IBusController registerBus, YuntuFlexCAN peripheral)
            {
                Equal(busy, registerBus.ReadDoubleWord(mailbox) & busy, "The receive mailbox is still BUSY");
                Equal(oldData, registerBus.ReadDoubleWord(mailboxData), "The pending copy retains the old mailbox data");
                Equal(0, registerBus.ReadDoubleWord(flags) & mailboxFlag, "A pending copy leaves IFLAG clear");
                Equal(0, peripheral.Mailbox0To15.IsSet ? 1u : 0u, "A pending copy keeps the mailbox IRQ low");
            }
        }

        private static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }
    }
}
