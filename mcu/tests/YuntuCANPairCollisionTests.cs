using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode
{
    public static class YuntuCANPairCollisionTests
    {
        public static void CheckYuntuCANPairStuff(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var esr = YuntuCANPair.Base(0) + 0x20;
            const uint stuffError = 1u << 10, protocolErrors = 0xfc00;
            const ulong bit = 2_000, sof = bit, stuff = sof + 5 * bit, sample = stuff + 1_625;
            pair.Arm(0, 0, 0xa5);
            // SOF and ID10..ID7 are dominant. Override the recessive stuff bit only at CAN0 RXD.
            pair.AdvanceTo(stuff);
            pair.Expect(portE.IsDrivingHigh(5), "CAN0 transmits a recessive stuff bit during arbitration");
            portE.OnGPIO(4, false);
            pair.AdvanceTo(sample - 1);
            pair.Expect((machine.SystemBus.ReadDoubleWord(esr) & protocolErrors) == 0, "no error until the stuff bit sample");
            pair.AdvanceTo(sample);
            var status = machine.SystemBus.ReadDoubleWord(esr);
            pair.Expect((status & protocolErrors) == stuffError, $"CAN0 must report only STFERR, ESR1={status:x8}");
            pair.AdvanceTo(stuff + bit - 1);
            portE.OnGPIO(4, true);
            pair.Expect(portE.IsDrivingHigh(5), "CAN0 waits for the next bit before signaling the error");
            pair.AdvanceTo(stuff + bit);
            pair.Expect(!portE.IsDrivingHigh(5), "CAN0 starts an active error flag");
            // CAN 2.0 B, fault confinement rule 3, exception 2.
            pair.Expect(pair.Errors(0) == 0, "an overridden recessive arbitration stuff bit leaves TEC unchanged");
            pair.Expect(pair.Sent.Count == 0 && pair.Flags(0) == 0 && pair.Flags(1) == 0, "the malformed frame remains unpublished");
            Console.WriteLine("CAN0 reports an arbitration stuff error without increasing TEC");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANPairCollision(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var portC = (YuntuGPIO)machine["sysbus.gpioc"];
            const ulong bit = 2_000, sample = 1_625, sof = bit;
            // SOF, 11 ID bits, RTR, IDE, r0 and DLC occupy 19 bits plus one stuff bit in DLC.
            const ulong data = sof + 20 * bit;
            const ulong firstFlag = data + bit;
            // 0x25 starts 001. Bit 5 is CAN1's first recessive bit under CAN0's active flag.
            const ulong secondFlag = data + 3 * bit;
            const ulong release = secondFlag + 6 * bit, retry = release + (8 + 3) * bit;
            pair.Arm(0, 0x123, 0xa5);
            pair.Arm(1, 0x123, 0x25);

            CheckError(0, data);
            pair.Expect(pair.Errors(1) == 0, "CAN1 still sends a matching dominant bit");
            CheckPins(firstFlag - 1, true, false);
            CheckPins(firstFlag, false, false);
            CheckError(1, data + 2 * bit);
            CheckPins(secondFlag - 1, false, true);
            CheckPins(secondFlag, false, false);
            CheckPins(firstFlag + 6 * bit - 1, false, false);
            CheckPins(firstFlag + 6 * bit, true, false);
            CheckPins(release - 1, true, false);
            CheckPins(release, true, true);
            CheckPins(retry - 1, true, true);
            CheckPins(retry, false, false);
            pair.Expect(pair.Errors(0) == 8 && pair.Errors(1) == 8, "both transmitters retry with one bit error each");
            pair.Expect(pair.Sent.Count == 0 && pair.Flags(0) == 0 && pair.Flags(1) == 0,
                "neither colliding frame completes or reaches a receive mailbox");
            Console.WriteLine("CAN0 and CAN1 detect conflicting data, overlap active error flags and retry together");
            Environment.ExitCode = 0;

            void CheckError(int node, ulong start)
            {
                const uint bit1Error = 1u << 15;
                var esr = YuntuCANPair.Base(node) + 0x20;
                pair.AdvanceTo(start + sample - 1);
                pair.Expect(pair.Errors(node) == 0 && (machine.SystemBus.ReadDoubleWord(esr) & 0xfc06) == 0,
                    $"CAN{node} has no error before sampling its recessive bit");
                pair.AdvanceTo(start + sample);
                var status = machine.SystemBus.ReadDoubleWord(esr);
                pair.Expect(pair.Errors(node) == 8 && (status & 0xfc00) == bit1Error,
                    $"CAN{node} must report BIT1ERR at the sample, ESR1={status:x8}, ECR={pair.Errors(node):x8}");
            }

            void CheckPins(ulong ns, bool pe5, bool pc7)
            {
                pair.AdvanceTo(ns);
                pair.Expect(portE.IsDrivingHigh(5) == pe5 && portC.IsDrivingHigh(7) == pc7,
                    $"expected PE5 high={pe5}, PC7 high={pc7}");
            }
        }
    }
}
