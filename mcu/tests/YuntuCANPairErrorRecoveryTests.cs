using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode
{
    public static class YuntuCANPairErrorRecoveryTests
    {
        public static void CheckYuntuCANPairErrorRecovery(this IMachine machine)
            => CheckDelimiter(machine, 64_000, formError: true);

        public static void CheckYuntuCANPairOverload(this IMachine machine)
            => CheckDelimiter(machine, 74_000, formError: false);

        public static void CheckYuntuCANPairDominant(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var portC = (YuntuGPIO)machine["sysbus.gpioc"];
            const ulong bit = 2_000, sample = 1_625, firstRelease = 56_000, secondRelease = firstRelease + 2 * bit;
            pair.Arm(0, 0x123, 0xa5);
            pair.Arm(1, 0x123, 0x25);
            pair.AdvanceTo(firstRelease);
            pair.Expect(portE.IsDrivingHigh(5) && !portC.IsDrivingHigh(7), "CAN1 extends CAN0's error flag by two bits");
            pair.AdvanceTo(secondRelease);
            pair.Expect(portE.IsDrivingHigh(5) && portC.IsDrivingHigh(7), "both transmitters have released their active flags");
            pair.Expect(pair.Errors(0) == 8 && pair.Errors(1) == 8, "each transmitter has reported one bit error");
            portE.OnGPIO(4, false);
            portC.OnGPIO(6, false);

            // CAN 2.0 B, fault confinement rule 6. Count each group of eight dominant
            // samples after the node's own six-bit flag, including the peer's overlap.
            CheckIncrement(0, firstRelease + 7 * bit + sample, 16);
            CheckIncrement(1, secondRelease + 7 * bit + sample, 16);
            CheckIncrement(0, firstRelease + 15 * bit + sample, 24);
            CheckIncrement(1, secondRelease + 15 * bit + sample, 24);
            pair.AdvanceTo(620_000);
            for(var node = 0; node < 2; node++)
            {
                const uint faultMask = 3u << 4, busOff = 2u << 4, busOffInterrupt = 1u << 2;
                var status = machine.SystemBus.ReadDoubleWord(YuntuCANPair.Base(node) + 0x20);
                pair.Expect((status & (faultMask | busOffInterrupt)) == (busOff | busOffInterrupt),
                    $"CAN{node} must enter bus-off with RXD held dominant, ESR1={status:x8}");
            }
            pair.Expect(pair.Sent.Count == 0 && pair.Flags(0) == 0 && pair.Flags(1) == 0,
                "a permanently dominant bus cannot complete either frame");
            Console.WriteLine("CAN0 and CAN1 count excessive dominant bits after their own error flags and enter bus-off");
            Environment.ExitCode = 0;

            void CheckIncrement(int node, ulong at, uint expected)
            {
                pair.AdvanceTo(at - 1);
                pair.Expect(pair.Errors(node) == expected - 8, $"CAN{node} must wait for the eighth dominant sample");
                pair.AdvanceTo(at);
                pair.Expect(pair.Errors(node) == expected, $"CAN{node} expected TEC={expected}, ECR={pair.Errors(node):x8}");
            }
        }

        private static void CheckDelimiter(IMachine machine, ulong pulse, bool formError)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var portC = (YuntuGPIO)machine["sysbus.gpioc"];
            pair.Arm(0, 0x123, 0xa5);
            pair.Arm(1, 0x123, 0x25);
            pair.AdvanceTo(59_999);
            pair.Expect(portE.IsDrivingHigh(5) && !portC.IsDrivingHigh(7), "only CAN1 still drives its error flag");
            CheckPins(60_000, true);
            pair.AdvanceTo(pulse);
            portE.OnGPIO(4, false);
            portC.OnGPIO(6, false);
            pair.AdvanceTo(pulse + 1_999);
            portE.OnGPIO(4, true);
            portC.OnGPIO(6, true);

            // CAN 2.0 B, 3.2.4 and 7.2. Only the last delimiter bit requests overload.
            var flag = pulse + 2_000;
            var release = flag + 6 * 2_000;
            var retry = release + 11 * 2_000;
            CheckPins(flag, false);
            for(var node = 0; node < 2; node++)
            {
                var status = machine.SystemBus.ReadDoubleWord(YuntuCANPair.Base(node) + 0x20);
                pair.Expect(((status & (1u << 11)) != 0) == formError && pair.Errors(node) == (formError ? 16 : 8),
                    $"CAN{node} delimiter error status={status:x8} ECR={pair.Errors(node):x8}");
            }
            CheckPins(release - 1, false);
            CheckPins(release, true);
            CheckPins(retry - 1, true);
            CheckPins(retry, false);
            pair.Expect(pair.Sent.Count == 0 && pair.Flags(0) == 0 && pair.Flags(1) == 0, "both MB1 transmissions remain pending");
            Console.WriteLine(formError ? "CAN0 and CAN1 signal a form error during the error delimiter"
                : "CAN0 and CAN1 signal overload on the last delimiter bit without increasing TEC");
            Environment.ExitCode = 0;

            void CheckPins(ulong ns, bool high)
            {
                pair.AdvanceTo(ns);
                pair.Expect(portE.IsDrivingHigh(5) == high && portC.IsDrivingHigh(7) == high, $"expected both TXD pins high={high}");
            }
        }
    }
}
