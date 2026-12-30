using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode
{
    public static class YuntuCANPairStateTests
    {
        public static void CheckYuntuCANPairRelease(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var portC = (YuntuGPIO)machine["sysbus.gpioc"];
            pair.Arm(0, 0x123, 0xa5);
            pair.AdvanceTo(3_000); // Halfway through SOF, before the receiver samples it.
            pair.Expect(portE.IsDrivingLow(5) && !portC.IsExternalHigh(6), "CAN0 holds the shared bus dominant");
            machine.SystemBus.WriteDoubleWord(0x4007d0c0, 3); // IPC48.SWREN while PE5 is low.
            pair.Expect(!portE.IsDrivingLow(5) && !portE.IsDrivingHigh(5), "reset must release PE5");
            pair.Expect(portE.IsExternalHigh(4) && portC.IsExternalHigh(6), "both receivers must see the bus return to recessive");
            pair.AdvanceTo(120_000);
            pair.Expect(pair.Sent.Count == 0 && pair.Errors(1) == 0 && pair.Flags(1) == 0,
                "the short SOF pulse causes no completed frame or receive error");
            Console.WriteLine("Reset releases dominant CAN0 TXD before the CAN1 SOF sample");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANPairReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            const ulong ipc48 = 0x4007d0c0;
            const uint clockEnable = 1, softwareReset = 2;
            var bus = machine.SystemBus;
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            pair.Arm(0, 0x123, 0xa5);
            pair.Arm(1, 0x023, 0xa5);
            pair.AdvanceTo(9_624);
            pair.Expect(pair.State(0) == Tx && pair.State(1) == Tx, "both transmitters contend before the ID8 sample");
            pair.AdvanceTo(9_625);
            pair.Expect(pair.State(0) == Rx && pair.State(1) == Tx, "CAN0 loses arbitration on ID8");
            pair.AdvanceTo(40_000);
            pair.Expect(pair.State(0) == Rx && pair.State(1) == Tx && pair.Flags(0) == 0, "CAN0 is receiving when reset starts");
            bus.WriteDoubleWord(ipc48, clockEnable | softwareReset);
            pair[1].SetHostAck(true); // An independent receiver acknowledges the surviving transmission.
            pair.Expect(pair.State(0) == 0 && pair.State(1) == Tx, "IPC48 reset stops only CAN0");

            pair.AdvanceTo(109_999);
            pair.Expect(pair.Sent.Count == 0 && pair.Flags(1) == 0, "CAN1 cannot complete before the original EOF");
            CheckWinner(pair);
            bus.WriteDoubleWord(YuntuCANPair.Base(1) + Flags, 2);
            pair.AdvanceTo(112_021);
            CheckResetNode("the canceled receive cannot publish MB0 at the move-in deadline");
            pair.AdvanceTo(116_000);
            CheckResetNode("CAN0 cannot retry MB1 after intermission");
            pair.Expect((portE.ReadDoubleWord(0x10) & (1u << 5)) != 0, "released PE5 stays recessive at the retry SOF");
            pair.AdvanceTo(230_000);
            CheckResetNode("CAN0 stays idle past the entire retry and intermission");
            pair.Expect(pair.Flags(1) == 0 && !pair[1].Mailbox0To15.IsSet && pair.Errors(1) == 0,
                "CAN1 reports no retry, extra reception or error");
            Console.WriteLine("CAN0 reset after arbitration loss cancels reception and retry without disturbing CAN1");
            Environment.ExitCode = 0;

            void CheckResetNode(string message) => pair.Expect(pair.Sent.Count == 1 && pair.State(0) == 0 &&
                pair.Flags(0) == 0 && !pair[0].Mailbox0To15.IsSet, message);
        }

        public static void CheckYuntuCANPairAbort(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var bus = machine.SystemBus;
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var can0 = YuntuCANPair.Base(0);
            var mb1 = can0 + 0x90;
            const uint freeze = 1u << 30, abortEnable = 1u << 12, codeMask = 15u << 24, abort = 9u << 24, transmit = 12u << 24;

            // MCR.AEN is writable only in Freeze. Allow CAN0 to integrate again before SOF.
            var running = bus.ReadDoubleWord(can0) | freeze;
            bus.WriteDoubleWord(can0, running | Halt);
            bus.WriteDoubleWord(can0, running | Halt | abortEnable);
            bus.WriteDoubleWord(can0, running | abortEnable);
            YuntuCANPair.RunFor(22_000);
            pair.Start();
            pair.Expect((bus.ReadDoubleWord(can0) & abortEnable) != 0, "CAN0 has abort enabled");
            pair.Arm(0, 0x123, 0xa5);
            pair.Arm(1, 0x023, 0xa5);
            pair.AdvanceTo(9_000);
            pair.Expect(pair.State(0) == Tx && pair.State(1) == Tx, "both controllers are transmitting ID8");
            bus.WriteDoubleWord(mb1, abort);
            pair.AdvanceTo(9_624);
            pair.Expect(pair.State(0) == Tx && Code() == transmit && pair.Flags(0) == 0 && !pair[0].Mailbox0To15.IsSet,
                "an abort during TX waits for the arbitration result");
            pair.AdvanceTo(9_625);
            pair.Expect(pair.State(0) == Rx && pair.State(1) == Tx, "CAN0 loses the ID8 sample and becomes a receiver");
            pair.Expect(Code() == abort && pair.Flags(0) == 2 && pair[0].Mailbox0To15.IsSet,
                "arbitration loss acknowledges the pending MB1 abort");
            bus.WriteDoubleWord(can0 + Flags, 2);
            pair.Expect(!pair[0].Mailbox0To15.IsSet, "clearing the abort flag releases the mailbox IRQ");

            CheckWinner(pair);
            pair.AdvanceTo(112_021);
            pair.Expect(pair.Flags(0) == 1 && pair[0].Mailbox0To15.IsSet, "CAN0 receives 023#A5 in MB0 after aborting MB1");
            pair.CheckClassic(0, 0x023, 0xa5);
            bus.WriteDoubleWord(can0 + Flags, 1);
            bus.WriteDoubleWord(YuntuCANPair.Base(1) + Flags, 2);
            pair.AdvanceTo(116_000);
            pair.Expect(pair.State(0) != Tx && portE.IsDrivingHigh(5), "PE5 stays recessive at the retry SOF");
            pair.AdvanceTo(230_000);
            pair.Expect(pair.Sent.Count == 1 && Code() == abort && pair.Flags(0) == 0 && pair.Flags(1) == 0,
                "the aborted frame never retries or reports a second completion");
            pair.Expect(pair.Errors(0) == 0 && pair.Errors(1) == 0, "arbitration and abort leave REC and TEC clear");
            Console.WriteLine("CAN0 consumes the pending abort on arbitration loss and receives CAN1 without retry");
            Environment.ExitCode = 0;

            uint Code() => bus.ReadDoubleWord(mb1) & codeMask;
        }

        public static void CheckYuntuCANPairTimestamp(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var bus = machine.SystemBus;
            var can0 = YuntuCANPair.Base(0);
            var control2 = can0 + 0x34;
            const uint captureSOF = 2u << 6, timestampMask = 0xfu << 6, timerBase = 0x3100, highBase = 0xa5b60000;
            var active = bus.ReadDoubleWord(can0);
            bus.WriteDoubleWord(can0, active | Halt);
            // Keep the legacy TIMER in the mailbox while the independent HR timer captures SOF.
            bus.WriteDoubleWord(control2, (bus.ReadDoubleWord(control2) & ~timestampMask) | captureSOF);
            bus.WriteDoubleWord(can0, active);
            YuntuCANPair.RunFor(23_000); // Eleven idle bits plus half a bit of TIMER phase.
            pair.Start();
            bus.WriteDoubleWord(can0 + 8, timerBase);
            bus.WriteDoubleWord(YuntuCANPair.Base(1) + 8, timerBase);
            pair[0].ConfigureHighResolutionTimer(1_000_000, highBase);
            pair.Arm(0, 0x523, 0x3c);
            pair.Arm(1, 0x123, 0xa5);
            pair.AdvanceTo(5_625);
            pair.Expect(pair.State(0) == Rx, "CAN0 must lose at ID10");
            pair.AdvanceTo(5_999);
            for(var node = 0; node < 2; node++)
            {
                pair.Expect(bus.ReadDoubleWord(YuntuCANPair.Base(node) + 8) == timerBase + 2,
                    $"CAN{node} TIMER must wait for the ID9 boundary after arbitration");
            }
            pair.AdvanceTo(6_000);
            var capture = bus.ReadDoubleWord(can0 + 8);
            pair.Expect(capture == timerBase + 3, $"TIMER at ID9 was {capture:x4}");
            pair.Expect(bus.ReadDoubleWord(YuntuCANPair.Base(1) + 8) == capture, "both nodes count ID9 at the same instant");
            pair.AdvanceTo(113_000);
            pair.Expect(pair.Flags(0) == 1, "CAN0 must receive the winning frame before retry");
            var legacy = bus.ReadDoubleWord(can0 + 0x80) & 0xffff;
            var high = bus.ReadDoubleWord(can0 + 0xc30);
            pair.CheckClassic(0, 0x123, 0xa5);
            pair.Expect(legacy == capture && high == highBase + 2,
                $"MB0 must retain the ID9 TIMER and SOF HR captures, observed {legacy:x4} and {high:x8}");
            Console.WriteLine("CAN0 retains SOF and ID9 timestamps after losing arbitration at ID10");
            Environment.ExitCode = 0;
        }

        private static void CheckWinner(YuntuCANPair pair)
        {
            pair.AdvanceTo(110_000);
            pair.Expect(pair.Sent.Count == 1 && pair.Sent[0].Node == 1 && pair.Sent[0].Frame.Id == 0x023 &&
                pair.Sent[0].Frame.Data.Length == 1 && pair.Sent[0].Frame.Data[0] == 0xa5 && pair.Flags(1) == 2 &&
                pair[1].Mailbox0To15.IsSet && pair.Flags(0) == 0, "CAN1 completes MB1 with 023#A5 at EOF");
        }

        private const uint Tx = 1u << 6, Rx = 1u << 3, Halt = 1u << 28, Flags = 0x30;
    }
}
