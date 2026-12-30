using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.I2C;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuTMUPadTests
    {
        public static void CheckYuntuTMUPads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new TMUPadFixture(machine);
            fixture.CheckCIMTriggerClock();
            fixture.CheckPinRoutes();
            fixture.CheckInputPulls();
            fixture.CheckPTUTrigger();
            fixture.CheckReentrantPadFanout();
            fixture.CheckI2CTriggers();
            fixture.CheckMuxClockAndReset();
            fixture.CheckCIMRearmedAtExpiry();
            Console.WriteLine("Yuntu TMU pad checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCIMTriggerFromCPU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckCIMTriggerFromCPU();
            Console.WriteLine("Yuntu CIM guest trigger checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCIMTriggerStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckCIMTriggerStoreMultiple();
            Console.WriteLine("CIM SWTRIG starts one pulse at the guest store");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCIMFPUInterruptTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckCIMFPUInterruptTiming();
            Console.WriteLine("CIM FPUIE gates IRQ17 at each guest store");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMURouteFromCPU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckADCTriggerFromCPU(ADCTriggerWrite.SelectSource);
            Console.WriteLine("Yuntu TMU guest route checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMUStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckStoreMultiple(throughPads: false);
            Console.WriteLine("Yuntu TMU guest STMIA route checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPCTRLStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckStoreMultiple(throughPads: true);
            Console.WriteLine("Yuntu PCTRLB guest STMIA pad checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMUPadPullFromCPU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckADCTriggerFromCPU(ADCTriggerWrite.EnablePadPullUp);
            Console.WriteLine("Yuntu PCTRL guest TMU trigger checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMUGateFromCPU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckADCTriggerFromCPU(ADCTriggerWrite.EnableClock);
            Console.WriteLine("Yuntu IPC guest TMU gate checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMUGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckGuestGateFault();
            Console.WriteLine("TMU guest register access requires the IPC72 bus clock");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMURoutesInLowPower(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TMUPadFixture(machine).CheckRoutesInLowPower();
            Console.WriteLine("Yuntu TMU low-power route checks passed");
            Environment.ExitCode = 0;
        }

        private enum ADCTriggerWrite { SelectSource, EnableClock, EnablePadPullUp }

        private sealed class TMUPadFixture
        {
            public TMUPadFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
                gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
                gpioc = (YuntuGPIO)machine["sysbus.gpioc"];
                gpiod = (YuntuGPIO)machine["sysbus.gpiod"];
                gpioe = (YuntuGPIO)machine["sysbus.gpioe"];
            }

            public void CheckGuestGateFault()
            {
                const uint vectors = 0x20000000, entry = 0x20000100, handler = 0x20000200, observations = 0x20000800;
                const uint faultStatus = 0xe000ed28, unread = 0xa5, supplyHigh = 1, input0 = 2;
                var cpu = (CortexM)machine["sysbus.cpu"];
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(PadSourcesLow, supplyHigh);
                bus.WriteDoubleWord(TMUClock, 0);
                Expect(bus.ReadDoubleWord(TMUClock) == 0 && bus.ReadDoubleWord(PadSourcesLow) == supplyHigh,
                    "IPC72 is closed and the monitor can read the retained MUX1 configuration");
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 12, handler | 1);
                bus.WriteDoubleWord(observations, 0);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={PadSourcesLow}
ldr r2, ={observations}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{input0}
str.n r1, [r0]
ldr r3, ={TMUClock}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #8]
movs r1, #{input0}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #12]
wfi
b .");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={observations}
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

                var faults = bus.ReadDoubleWord(observations);
                var ipc = bus.ReadDoubleWord(TMUClock);
                Expect(ipc == 1, $"the guest reopens IPC72 (PC=0x{cpu.PC.RawValue:x}, IPC72=0x{ipc:x})");
                Expect(faults == 2, $"a load and store to TMU.MUX1 with IPC72 closed each fault (observed {faults})");
                CheckFault(observations + 16, "load");
                CheckFault(observations + 32, "store");
                Expect(bus.ReadDoubleWord(observations + 4) == unread, "the faulting load leaves its destination register unchanged");
                Expect(bus.ReadDoubleWord(observations + 8) == supplyHigh, "the faulting store preserves the TMU.MUX1 route");
                Expect(bus.ReadDoubleWord(observations + 12) == input0, "the guest can write and read TMU.MUX1 with the bus clock");

                void CheckFault(ulong record, string operation)
                {
                    var ipsr = bus.ReadDoubleWord(record);
                    var cfsr = bus.ReadDoubleWord(record + 4);
                    var bfar = bus.ReadDoubleWord(record + 8);
                    Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == PadSourcesLow,
                        $"the closed-gate MUX1 {operation} raises a precise HardFault (IPSR=0x{ipsr:x}, CFSR=0x{cfsr:x}, BFAR=0x{bfar:x})");
                }
            }

            public void CheckPinRoutes()
            {
                bus.WriteDoubleWord(TMUClock, 1);

                var outputs = new (ulong PadControl, ulong PortAddress, int Pin)[]
                {
                    (PinControlA, GPIOA, 1), (PinControlB, GPIOB, 6), (PinControlB, GPIOB, 7),
                    (PinControlA, GPIOA, 0), (PinControlE, GPIOE, 10), (PinControlE, GPIOE, 11),
                };
                bus.WriteDoubleWord(PadSourcesLow, 0x01010101); // VDD on OUT0–3.
                bus.WriteDoubleWord(PadSourcesHigh, 0x0101); // VDD on OUT4–5.
                foreach(var (padControl, portAddress, pin) in outputs)
                {
                    Expect(!ReadPin(portAddress, pin), $"unselected TMU output pin {pin} at {portAddress:X}");
                    SelectFunction(padControl, pin, 7);
                    Expect(ReadPin(portAddress, pin), $"enabled TMU output pin {pin} at {portAddress:X}");
                }
                bus.WriteDoubleWord(PadSourcesLow, 0);
                bus.WriteDoubleWord(PadSourcesHigh, 0);
                foreach(var (_, portAddress, pin) in outputs)
                {
                    Expect(!ReadPin(portAddress, pin), $"cleared TMU output pin {pin} at {portAddress:X}");
                }

                var inputs = new (YuntuGPIO Port, ulong PadControl, int Pin)[]
                {
                    (gpiob, PinControlB, 5), (gpiob, PinControlB, 4),
                    (gpiob, PinControlB, 3), (gpiob, PinControlB, 2),
                    (gpiod, PinControlD, 3), (gpiod, PinControlD, 2), (gpioe, PinControlE, 3),
                    (gpiod, PinControlD, 5), (gpioc, PinControlC, 15), (gpioc, PinControlC, 14),
                };
                for(var input = 0; input < inputs.Length; input++)
                {
                    var (port, padControl, pin) = inputs[input];
                    bus.WriteDoubleWord(PadSourcesLow, (uint)(2 + input)); // INn to OUT0.
                    port.OnGPIO(pin, true);
                    Expect(!ReadPin(GPIOA, 1), $"IN{input} remains disconnected without ALT6");
                    SelectFunction(padControl, pin, 6);
                    Expect(ReadPin(GPIOA, 1), $"IN{input} forwards an already high pad");
                    port.OnGPIO(pin, false);
                    Expect(!ReadPin(GPIOA, 1), $"IN{input} propagates falling edge");
                    port.OnGPIO(pin, true);
                    Expect(ReadPin(GPIOA, 1), $"IN{input} propagates rising edge");
                    SelectFunction(padControl, pin, 1);
                    Expect(!ReadPin(GPIOA, 1), $"IN{input} deasserts after remux");
                    port.OnGPIO(pin, false);
                }
            }

            public void CheckInputPulls()
            {
                const int inputPin = 5, outputPin = 1;
                const ulong inputControl = PinControlB + 4 * inputPin;
                const uint gpioFunction = 1 << 8, tmuInputFunction = 6 << 8;
                const uint pullUp = 3, pullDown = 2;

                bus.WriteDoubleWord(PadSourcesLow, 2); // PB5 TMU_IN0 to PA1 TMU_OUT0.
                gpiob.ReleaseExternalInput(inputPin);
                bus.WriteDoubleWord(inputControl, gpioFunction | pullUp);
                Expect(ReadPin(GPIOB, inputPin) && !ReadPin(GPIOA, outputPin), "a pulled-up GPIO is disconnected from the TMU");

                bus.WriteDoubleWord(inputControl, tmuInputFunction | pullUp);
                Expect(ReadPin(GPIOA, outputPin), "selecting ALT6 forwards the existing pull-up to the TMU");
                gpiob.OnGPIO(inputPin, false);
                Expect(!ReadPin(GPIOA, outputPin), "an external low overrides the pull-up");
                gpiob.ReleaseExternalInput(inputPin);
                Expect(ReadPin(GPIOA, outputPin), "releasing the external low restores the pull-up");

                bus.WriteDoubleWord(inputControl, tmuInputFunction | pullDown);
                Expect(!ReadPin(GPIOA, outputPin), "changing the pull direction updates the TMU without remuxing");
                gpiob.OnGPIO(inputPin, true);
                Expect(ReadPin(GPIOA, outputPin), "an external high overrides the pull-down");
                gpiob.ReleaseExternalInput(inputPin);
                Expect(!ReadPin(GPIOA, outputPin), "releasing the external high restores the pull-down");

                bus.WriteDoubleWord(inputControl, tmuInputFunction | pullUp);
                Expect(ReadPin(GPIOA, outputPin), "restoring the pull-up updates the selected TMU input");
                bus.WriteDoubleWord(inputControl, gpioFunction | pullUp);
                Expect(ReadPin(GPIOB, inputPin) && !ReadPin(GPIOA, outputPin), "remuxing disconnects the TMU while the pad stays high");
                SelectFunction(PinControlB, inputPin, 1);
            }

            public void CheckPTUTrigger()
            {
                const ulong clockDividers = 0x4007c004;
                var originalDividers = bus.ReadDoubleWord(clockDividers);
                bus.WriteDoubleWord(clockDividers, 0x00010301); // 12 MHz fast bus.
                bus.WriteDoubleWord(PTU0Clock, 1);
                bus.WriteDoubleWord(PTU0 + 0x08, 1);
                bus.WriteDoubleWord(PTU0 + 0x10, 12);
                bus.WriteDoubleWord(PTU0 + 0x18, 6); // IRQ at 500 ns.
                bus.WriteDoubleWord(PTU0 + 0x190, 1);
                bus.WriteDoubleWord(PTU0 + 0x194, 0x00090003); // Pulse from 250 to 750 ns.
                bus.WriteDoubleWord(PadSourcesLow, 36); // PTU0 pulse out to PA1.
                bus.WriteDoubleWord(PTU0Source, 2); // PTB5 to PTU0 trigger input.
                bus.WriteDoubleWord(PTU0, 1);

                gpiob.OnGPIO(5, true);
                RunFor(1_000);
                Expect(bus.ReadDoubleWord(PTU0 + 0xc) == 0 && !ReadPin(GPIOA, 1),
                    "GPIO-mode PB5 does not trigger PTU0");
                gpiob.OnGPIO(5, false);
                SelectFunction(PinControlB, 5, 6);
                gpiob.OnGPIO(5, true);
                gpiob.OnGPIO(5, false);
                RunFor(249);
                Expect(!ReadPin(GPIOA, 1), "PTU0 pad before PODLY0 match");
                RunFor(1);
                Expect(ReadPin(GPIOA, 1) && bus.ReadDoubleWord(PTU0 + 0xc) == 0, "PTU0 pad at PODLY0 match");
                RunFor(250);
                Expect(ReadPin(GPIOA, 1) && bus.ReadDoubleWord(PTU0 + 0xc) == 1, "PTU0 interrupt at INTDLY match");
                RunFor(250);
                Expect(!ReadPin(GPIOA, 1), "PTU0 pad at PODLY1 match");
                bus.WriteDoubleWord(clockDividers, originalDividers);
            }

            public void CheckI2CTriggers()
            {
                const ulong i2cBase = 0x40023000, ipcBase = 0x4007d08c;
                const uint busClock = 0x10101, softwareReset = 2;
                const uint startMatched = 0x154, startUnmatched = 0x156, stop = 0x200;
                const uint stopFlag = 1u << 4, nack = 1u << 6, repeatStart = 1u << 5;
                var sources = new uint[] { 55, 67, 85 };
                SelectFunction(PinControlA, 1, 7);
                SelectFunction(PinControlB, 6, 7);

                for(var index = 0; index < sources.Length; index++)
                {
                    var next = (index + 1) % sources.Length;
                    var master = (YuntuI2C)machine[$"sysbus.i2c{index}"];
                    var target = (YuntuI2C)machine[$"sysbus.i2c{next}"];
                    var originalPeer = master.TargetPeer;
                    var masterBase = i2cBase + (ulong)index * 0x1000;
                    var targetBase = i2cBase + (ulong)next * 0x1000;
                    var masterClock = ipcBase + (ulong)index * 4;
                    var targetClock = ipcBase + (ulong)next * 4;
                    var status = masterBase + 0xc;
                    var command = masterBase + 0x1c;
                    var targetStatus = targetBase + 0x10c;
                    var targetAddress = targetBase + 0x120;
                    bool MasterHigh() => ReadPin(GPIOA, 1);
                    bool TargetHigh() => ReadPin(GPIOB, 6);

                    master.TargetPeer = target;
                    bus.WriteDoubleWord(masterClock, busClock | softwareReset);
                    bus.WriteDoubleWord(targetClock, busClock | softwareReset);
                    bus.WriteDoubleWord(masterClock, busClock);
                    bus.WriteDoubleWord(targetClock, busClock);
                    bus.WriteDoubleWord(PadSourcesLow, sources[index] | ((sources[next] + 1) << 8));
                    bus.WriteDoubleWord(masterBase + 4, 0x3b3b0005); // 100 kbit/s, six divided cycles of START hold.
                    bus.WriteDoubleWord(masterBase + 8, 2); // Divide 48 MHz by four.
                    bus.WriteDoubleWord(masterBase, 1);
                    bus.WriteDoubleWord(targetBase + 0x11c, 0x54);
                    bus.WriteDoubleWord(targetBase + 0x100, 1);

                    bus.WriteDoubleWord(command, startMatched);
                    bus.WriteDoubleWord(command, startMatched);
                    bus.WriteDoubleWord(command, stop);
                    RunFor(89_999);
                    Expect(!MasterHigh() && !TargetHigh(), "a fresh START and its address phase leave both trigger outputs low");
                    RunFor(1);
                    Expect(MasterHigh() && TargetHigh(), $"I2C{index} and I2C{next} route repeated START to the TMU");
                    Expect((bus.ReadDoubleWord(targetStatus) & repeatStart) != 0, "target reports the repeated START with IRQs disabled");
                    bus.ReadDoubleWord(targetAddress);

                    RunFor(20);
                    bus.WriteDoubleWord(masterClock, busClock & ~1u);
                    RunFor(1000);
                    Expect(MasterHigh() && TargetHigh(), "the master clock gate pauses the trigger and SCL edge");
                    bus.WriteDoubleWord(masterClock, busClock);
                    RunFor(63);
                    Expect(MasterHigh() && TargetHigh(), "both triggers remain high after 83 ns of clock time");
                    RunFor(1);
                    Expect(!MasterHigh() && TargetHigh(), "the master trigger ends after one divided functional cycle");
                    RunFor(415);
                    Expect(TargetHigh(), "the target trigger is still high one nanosecond before the falling SCL edge");
                    RunFor(1);
                    Expect(!TargetHigh(), "the falling SCL edge clears the target trigger after START hold");

                    RunFor(99_499);
                    Expect(!MasterHigh() && !TargetHigh(), "STOP has not completed one nanosecond before its deadline");
                    RunFor(1);
                    Expect(MasterHigh() && TargetHigh(), "a matched STOP asserts both trigger outputs");
                    Expect((bus.ReadDoubleWord(status) & bus.ReadDoubleWord(targetStatus) & stopFlag) != 0,
                        "master and target report STOP through their existing status registers");
                    bus.ReadDoubleWord(targetAddress);
                    bus.WriteDoubleWord(status, stopFlag);
                    bus.WriteDoubleWord(targetStatus, stopFlag);
                    RunFor(5000);
                    Expect(!MasterHigh() && TargetHigh(), "the target STOP trigger stays high while SCL is idle");

                    bus.WriteDoubleWord(command, startUnmatched);
                    RunFor(499);
                    Expect(!MasterHigh() && TargetHigh(), "the next fresh START leaves the target STOP trigger high through the hold interval");
                    RunFor(1);
                    Expect(!TargetHigh(), "the first SCL falling edge of the new address releases the target STOP trigger");
                    RunFor(99_500);
                    Expect(MasterHigh() && !TargetHigh(), "an unmatched address triggers only the master's automatic STOP");
                    Expect((bus.ReadDoubleWord(status) & nack) != 0, "the unmatched address received a NACK");
                    RunFor(84);
                    bus.WriteDoubleWord(status, stopFlag | nack);
                    bus.WriteDoubleWord(command, startMatched);
                    bus.WriteDoubleWord(command, stop);
                    RunFor(100_000);
                    Expect(MasterHigh() && TargetHigh(), "the next matched STOP rearms both trigger outputs");
                    bus.WriteDoubleWord(targetClock, busClock | softwareReset);
                    Expect(MasterHigh() && !TargetHigh(), "target IPC reset clears the latched target trigger");
                    bus.WriteDoubleWord(masterClock, busClock | softwareReset);
                    Expect(!MasterHigh(), "master IPC reset clears the active master pulse");
                    master.TargetPeer = originalPeer;
                }
                bus.WriteDoubleWord(PadSourcesLow, 0);
            }

            public void CheckMuxClockAndReset()
            {
                bus.WriteDoubleWord(PTU0Source, 0);
                bus.WriteDoubleWord(PadSourcesLow, 0x80000002); // Locked IN0 to OUT0.
                gpiob.OnGPIO(5, true);
                Expect(ReadPin(GPIOA, 1), "locked route forwards input");
                bus.WriteDoubleWord(PadSourcesLow, 0);
                Expect(bus.ReadDoubleWord(PadSourcesLow) == 0x80000002 && ReadPin(GPIOA, 1),
                    "locked selector retains its route");
                bus.WriteDoubleWord(TMUClock, 0);
                Expect(!ReadPin(GPIOA, 1), "clock gate lowers output");
                gpiob.OnGPIO(5, false);
                gpiob.OnGPIO(5, true);
                Expect(!ReadPin(GPIOA, 1), "clock gate masks source edges");
                bus.WriteDoubleWord(TMUClock, 1);
                Expect(ReadPin(GPIOA, 1), "clock re-enable routes current pad level");
                bus.WriteDoubleWord(TMUClock, 3);
                Expect(bus.ReadDoubleWord(PadSourcesLow) == 0 && !ReadPin(GPIOA, 1),
                    "IPC reset clears lock and selector");
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(PadSourcesLow, 2);
                Expect(ReadPin(GPIOA, 1), "software reset preserves the external level at PB5");

                machine.Reset();
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(PadSourcesLow, 2);
                SelectFunction(PinControlA, 1, 7);
                Expect(!ReadPin(GPIOA, 1), "system reset disconnects the source pad");
                SelectFunction(PinControlB, 5, 6);
                Expect(ReadPin(GPIOA, 1), "reselecting PB5 after system reset observes the retained external level");
            }

            public void CheckReentrantPadFanout()
            {
                bus.WriteDoubleWord(PTU0Source, 0);
                bus.WriteDoubleWord(PadSourcesLow, 0x0202); // IN0 drives PA1 and PB6.
                bus.WriteDoubleWord(GPIOB + 0x80 + 6 * 4, 9); // Rising-edge interrupt on PB6.
                var outputChanged = false;
                void LowerSourceOnOutput(uint highPins)
                {
                    if((highPins & (1u << 1)) != 0)
                    {
                        outputChanged = true;
                        gpiob.OnGPIO(5, false);
                    }
                }

                gpioa.OutputsChanged += LowerSourceOnOutput;
                try
                {
                    gpiob.OnGPIO(5, true);
                }
                finally
                {
                    gpioa.OutputsChanged -= LowerSourceOnOutput;
                }
                Expect(outputChanged && !ReadPin(GPIOA, 1) && !ReadPin(GPIOB, 6),
                    "fan-out follows the settled input after a pad callback changes the source");
                Expect((bus.ReadDoubleWord(GPIOB + 0x1c) & (1u << 6)) == 0, "stale fan-out does not raise a PB6 edge flag");
                gpiob.OnGPIO(5, true);
                Expect(ReadPin(GPIOA, 1) && ReadPin(GPIOB, 6), "both outputs still receive subsequent edges");
                Expect((bus.ReadDoubleWord(GPIOB + 0x1c) & (1u << 6)) != 0, "the next PB6 rising edge sets its flag");
                gpiob.OnGPIO(5, false);
                Expect(!ReadPin(GPIOA, 1) && !ReadPin(GPIOB, 6), "both outputs fall on the next input edge");
                bus.WriteDoubleWord(GPIOB + 0x1c, 1u << 6);
                bus.WriteDoubleWord(GPIOB + 0x80 + 6 * 4, 0);
            }

            public void CheckCIMTriggerClock()
            {
                var power = (YuntuPowerController)machine["sysbus.pcu"];
                var clock = (YuntuSystemClock)machine["sysbus.scu"];
                const ulong clockDividers = 0x4007c004, softwareTrigger = 0x4007b014;
                const uint coreAndBusDividedBySix = 0x00050501, cimSource = 63;
                var originalDividers = bus.ReadDoubleWord(clockDividers);
                bus.WriteDoubleWord(clockDividers, coreAndBusDividedBySix);
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(PadSourcesLow, cimSource);
                SelectFunction(PinControlA, 1, 7);

                bus.WriteDoubleWord(softwareTrigger, 6);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 6 && !ReadPin(GPIOA, 1), "SWTCNT can be loaded with SWT clear");
                bus.WriteDoubleWord(softwareTrigger, 7);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 7 && ReadPin(GPIOA, 1), "SWT asserts the routed pulse immediately");
                RunFor(374);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 7 && ReadPin(GPIOA, 1), "SWTCNT holds until the first bus cycle completes");
                RunFor(1);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 5 && ReadPin(GPIOA, 1), "SWTCNT decrements at the exact 375 ns bus cycle");
                RunFor(125);
                power.OnGPIO(0, true);
                Expect(clock.FastBusFrequency == 0, "the PCU stops the fast bus on DeepSleep entry");
                RunFor(5000);
                var paused = bus.ReadDoubleWord(softwareTrigger);
                var pinHigh = ReadPin(GPIOA, 1);
                Expect(paused == 5 && pinHigh, $"DeepSleep pauses SWTCNT and preserves the routed level. SWTRIG={paused}, PA1={pinHigh}");
                power.OnGPIO(0, false);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 5 && ReadPin(GPIOA, 1), "wake keeps the in-flight pulse asserted");
                RunFor(249);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 5 && ReadPin(GPIOA, 1), "the interrupted bus cycle retains its remaining time");
                RunFor(1);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 3 && ReadPin(GPIOA, 1), "the second bus cycle completes at 750 active ns");
                RunFor(374);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 3 && ReadPin(GPIOA, 1), "the third bus cycle remains active through 1124 ns");
                RunFor(1);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 0 && !ReadPin(GPIOA, 1), "the third cycle clears SWT and the routed pulse");

                bus.WriteDoubleWord(softwareTrigger, 1);
                RunFor(124);
                bus.WriteDoubleWord(TMUClock, 0);
                RunFor(250);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 1 && !ReadPin(GPIOA, 1), "the TMU gate masks the minimum pulse while the CIM counts");
                RunFor(1);
                bus.WriteDoubleWord(TMUClock, 1);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 0 && !ReadPin(GPIOA, 1), "ungating the TMU cannot replay an expired CIM pulse");

                bus.WriteDoubleWord(softwareTrigger, 7);
                RunFor(375);
                bus.WriteDoubleWord(clockDividers, 0x00050201); // Core /6, fast bus /3.
                Expect(bus.ReadDoubleWord(softwareTrigger) == 5 && ReadPin(GPIOA, 1), "changing the divider retains two pending bus cycles");
                RunFor(187);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 5, "the next cycle has not reached 187.5 ns");
                RunFor(1);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 3 && ReadPin(GPIOA, 1), "SWTCNT decrements at the new period");
                RunFor(186);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 3 && ReadPin(GPIOA, 1), "the pulse remains high at 374 ns after the divider change");
                RunFor(1);
                Expect(bus.ReadDoubleWord(softwareTrigger) == 0 && !ReadPin(GPIOA, 1), "the two remaining cycles end exactly 375 ns after the divider change");

                bus.WriteDoubleWord(PadSourcesLow, 0);
                SelectFunction(PinControlA, 1, 0);
                bus.WriteDoubleWord(clockDividers, originalDividers);
            }

            public void CheckRoutesInLowPower()
            {
                var power = (YuntuPowerController)machine["sysbus.pcu"];
                var clock = (YuntuSystemClock)machine["sysbus.scu"];
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                const ulong pcuControl = 0x4007e00c;
                const int output0 = 4; // MUX1.SEL0 routes to TMU OUT0.
                var route = (GPIO)tmu.Connections[output0];
                SelectFunction(PinControlB, 5, 6); // PB5 is TMU IN0.
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(PadSourcesLow, 2);
                gpiob.OnGPIO(5, true);
                Expect(route.IsSet, "PB5 drives the configured route before sleep");

                var edges = 0;
                void CountEdge(bool _) => edges++;
                route.AddStateChangedHook(CountEdge);
                try
                {
                    foreach(var (mode, name) in new[] { (0u, "DeepSleep"), (3u, "Standby") })
                    {
                        bus.WriteDoubleWord(pcuControl, mode);
                        var edgesBeforeEntry = edges;
                        power.OnGPIO(0, true);
                        Expect(clock.FastBusFrequency == 0 && !power.IsPowerDown, $"the fast bus stops in {name}");
                        Expect(route.IsSet && edges == edgesBeforeEntry, $"entering {name} preserves a high route without an edge");
                        gpiob.OnGPIO(5, false);
                        Expect(!route.IsSet, $"PB5 falling edge is routed in {name}");
                        gpiob.OnGPIO(5, true);
                        Expect(route.IsSet && edges == edgesBeforeEntry + 2, $"PB5 rising edge is routed in {name}");

                        bus.WriteDoubleWord(TMUClock, 0);
                        Expect(!route.IsSet, $"the IPC gate blocks the TMU in {name}");
                        gpiob.OnGPIO(5, false);
                        gpiob.OnGPIO(5, true);
                        Expect(!route.IsSet, $"a fresh PB5 edge stays gated in {name}");
                        bus.WriteDoubleWord(TMUClock, 1);
                        Expect(route.IsSet, $"reopening the IPC gate restores the routed level in {name}");

                        var edgesBeforeExit = edges;
                        power.OnGPIO(0, false);
                        Expect(route.IsSet && edges == edgesBeforeExit, $"leaving {name} does not replay the edge");
                    }

                    bus.WriteDoubleWord(pcuControl, 1);
                    power.OnGPIO(0, true);
                    Expect(power.IsPowerDown && !route.IsSet, "PowerDown disables the TMU even with the IPC gate open");
                    var edgesInPowerDown = edges;
                    gpiob.OnGPIO(5, false);
                    gpiob.OnGPIO(5, true);
                    Expect(!route.IsSet && edges == edgesInPowerDown, "PB5 edges do not reach the TMU output in PowerDown");
                }
                finally
                {
                    route.RemoveStateChangedHook(CountEdge);
                    power.OnGPIO(0, false);
                }
            }

            public void CheckCIMRearmedAtExpiry()
            {
                const ulong clockDividers = 0x4007c004;
                const long softwareTrigger = 0x14;
                const ulong oldPulseDuration = 1125, newPulseDuration = 1875;
                var clock = (YuntuSystemClock)machine["sysbus.scu"];
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                var muxD = (YuntuPinControl)machine["sysbus.pctrld"];
                // Register the access first so both expiries are queued before it rearms SWTRIG.
                var access = new LimitTimer(machine.ClockSource, 96_000_000, clock, "CIM SWTRIG rewrite",
                    limit: 108, workMode: WorkMode.OneShot, eventEnabled: true);
                using var cim = new YuntuChipIntegration(machine, clock, nvic, cpu, gpiod, muxD);
                uint rearmed = 0;
                access.LimitReached += () =>
                {
                    cim.Reset();
                    cim.WriteDoubleWord(softwareTrigger, 11);
                    rearmed = cim.ReadDoubleWord(softwareTrigger);
                };

                var originalDividers = bus.ReadDoubleWord(clockDividers);
                bus.WriteDoubleWord(clockDividers, 0x00050501); // 375 ns per fast-bus cycle.
                try
                {
                    cim.WriteDoubleWord(softwareTrigger, 7);
                    access.Enabled = true;
                    RunFor(oldPulseDuration - 1);
                    Expect(rearmed == 0 && cim.SoftwareTrigger.IsSet, "the old SWTRIG pulse is still active before the collision");
                    RunFor(1);
                    Expect(rearmed == 11, "the earlier callback resets CIM and arms a five-cycle pulse");
                    Expect(cim.ReadDoubleWord(softwareTrigger) == 11, "the queued expiry leaves the replacement SWTRIG pulse high");
                    RunFor(newPulseDuration - 1);
                    Expect(cim.SoftwareTrigger.IsSet, "the replacement pulse remains high through the last cycle");
                    RunFor(1);
                    Expect(cim.ReadDoubleWord(softwareTrigger) == 0, "the replacement pulse expires at its own deadline");
                }
                finally
                {
                    cim.Reset();
                    access.Enabled = false;
                    bus.WriteDoubleWord(clockDividers, originalDividers);
                }
            }

            public void CheckCIMTriggerFromCPU()
            {
                var cpu = (CortexM)machine["sysbus.cpu"];
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const ulong clockDividers = 0x4007c004, gpioAClock = 0x4007d044;
                const uint outputPin = 1u << 1;
                bus.WriteDoubleWord(clockDividers, 0x00050501); // FIRC /6 /6 gives a 375 ns bus cycle.
                bus.WriteDoubleWord(gpioAClock, 1);
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(PadSourcesLow, 63); // CIM software trigger.
                SelectFunction(PinControlA, 1, 7);

                cpu.PerformanceInMips = 100;
                // Keep the trigger write and GPIO observations in straight-line guest code.
                cpu.AssembleBlock(code, @"
movw r0, #0xb014
movt r0, #0x4007
movw r1, #0x0500
movt r1, #0x2000
movw r4, #0x1010
movt r4, #0x4001
movs r2, #7
.rept 100
nop
.endr
str r2, [r0]
ldr r3, [r4]
str r3, [r1]
.rept 60
nop
.endr
ldr r3, [r4]
str r3, [r1, #4]
ldr r3, [r0]
str r3, [r1, #8]
.rept 65
nop
.endr
ldr r3, [r4]
str r3, [r1, #12]
ldr r3, [r0]
str r3, [r1, #16]
str r2, [r0]
.rept 62
nop
.endr
ldr r3, [r4]
str r3, [r1, #20]
.rept 68
nop
.endr
ldr r3, [r4]
str r3, [r1, #24]
b .
");
                for(var observation = observations; observation <= observations + 24; observation += 4)
                {
                    bus.WriteDoubleWord(observation, uint.MaxValue);
                }
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                var edgeTimes = new List<ulong>();
                var outputHigh = false;
                void RecordOutputEdge(uint highPins)
                {
                    var high = (highPins & outputPin) != 0;
                    if(high != outputHigh)
                    {
                        outputHigh = high;
                        edgeTimes.Add(machine.ClockSource.CurrentValue.Ticks);
                    }
                }

                gpioa.OutputsChanged += RecordOutputEdge;
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    gpioa.OutputsChanged -= RecordOutputEdge;
                }

                Expect(bus.ReadDoubleWord(observations) == 2, "the guest immediately sees the TMU pulse on PA1");
                Expect(bus.ReadDoubleWord(observations + 4) == 2, "PA1 remains high midway through the guest pulse");
                var activeCount = bus.ReadDoubleWord(observations + 8);
                Expect(activeCount == 5, $"the guest sees two bus cycles remaining after the first tick, got {activeCount}");
                Expect(bus.ReadDoubleWord(observations + 12) == 0, "PA1 goes low after the third bus cycle of the guest pulse");
                Expect(bus.ReadDoubleWord(observations + 16) == 0, "the guest reads SWTCNT and SWT clear after the pulse");
                Expect(bus.ReadDoubleWord(observations + 20) == 2 && bus.ReadDoubleWord(observations + 24) == 0,
                    "a second guest pulse expires on time without reading SWTRIG");
                var expectedWidth = TimeInterval.FromNanoseconds(1125).Ticks;
                Expect(edgeTimes.Count == 4, "PA1 records exactly two complete pulses");
                Expect(edgeTimes[1] - edgeTimes[0] == expectedWidth && edgeTimes[3] - edgeTimes[2] == expectedWidth,
                    "both guest pulses last exactly three bus periods on PA1");
            }

            public void CheckCIMTriggerStoreMultiple()
            {
                const uint vectors = 0x20000000, entry = 0x20000100, observation = 0x20000500;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var cim = (YuntuChipIntegration)machine["sysbus.cim"];
                var writes = new List<(long Offset, uint Value)>();
                var edges = new List<ulong>();
                ulong? enteredAt = null;

                bus.WriteDoubleWord(0x4007c004, 0x00050501); // 375 ns per fast-bus cycle.
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(entry, $@"
movw r0, #{FPUInterruptEnable & 0xffff}
movt r0, #{FPUInterruptEnable >> 16}
movs r1, #2
movs r2, #7
movw r3, #0
movt r3, #0x21
movw r4, #0x102
movw r5, #0x0500
movt r5, #0x2000
.rept 32
nop
.endr
stmia.w r0!, {{r1-r4}}
str r0, [r5]
wfi
b .");

                cpu.AddHook(entry, RecordEntry);
                bus.SetHookBeforePeripheralWrite<uint>(cim, RecordWrite);
                cim.SoftwareTrigger.AddStateChangedHook(RecordEdge);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(12_000);
                    Expect(writes.Count == 4, $"The four CIM registers dispatch once each, got {string.Join(", ", writes)}");
                    Expect(writes[0] == (0x10L, 2u) && writes[1] == (0x14L, 7u), "SWTRIG follows the FPUIE write");
                    Expect(writes[2] == (0x18L, 0x00210000u) && writes[3] == (0x1cL, 0x102u), "Both timer writes follow SWTRIG");
                    Expect(bus.ReadDoubleWord(FPUInterruptEnable) == 2 && bus.ReadDoubleWord(TimerClockOptions) == 0x00210000
                        && bus.ReadDoubleWord(TimerOptions) == 0x102, "both timer settings and FPUIE commit");
                    Expect(bus.ReadDoubleWord(observation) == TimerOptions + 4, "the guest completes address writeback");
                    Expect(enteredAt.HasValue && edges.Count == 2, "SWTRIG produces one complete pulse");
                    Expect(edges[0] - enteredAt.Value == 4_100, "the pulse starts at STMIA after 41 instructions");
                    Expect(edges[1] - edges[0] == 1125, "the pulse lasts three fast-bus cycles");
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(entry, RecordEntry);
                    bus.SetHookBeforePeripheralWrite<uint>(cim, null);
                    cim.SoftwareTrigger.RemoveStateChangedHook(RecordEdge);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }
                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value));
                    return value;
                }
                void RecordEdge(bool high) => edges.Add(machine.ClockSource.CurrentValue.Ticks);
            }

            public void CheckCIMFPUInterruptTiming()
            {
                const uint vectors = 0x20000000, entry = 0x20000100;
                const uint cpacr = 0xe000ed88;
                const uint interruptPending = 0xe000e200, interruptPendingClear = 0xe000e280;
                const uint divideByZero = 2, irq = 1u << 17;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var cim = (YuntuChipIntegration)machine["sysbus.cim"];
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(cpacr, 0xfu << 20);
                Expect(bus.ReadDoubleWord(FPUInterruptEnable) == 0, "FPUIE starts disabled");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                // Leave several instructions between each NVIC access and the next FPUIE store.
                cpu.AssembleBlock(entry, $@"
.fpu fpv5-sp-d16
cpsid i
movw r0, #{FPUInterruptEnable & 0xffff}
movt r0, #{FPUInterruptEnable >> 16}
movs r1, #{divideByZero}
movs r2, #0
movw r3, #{interruptPending & 0xffff}
movt r3, #{interruptPending >> 16}
mov.w r4, #{irq}
vmsr fpscr, r1
ldr.n r5, [r3]
.rept 10
nop
.endr
str.n r1, [r0]
ldr.n r6, [r3]
.rept 8
nop
.endr
str.n r2, [r0]
str.w r4, [r3, #{interruptPendingClear - interruptPending}]
ldr.n r7, [r3]
.rept 7
nop
.endr
str.n r1, [r0]
ldr.w r8, [r3]
vmrs r9, fpscr
wfi
b .");
                var edges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                void RecordEdge(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                cim.FPUInterrupt.AddStateChangedHook(RecordEdge);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(6_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cim.FPUInterrupt.RemoveStateChangedHook(RecordEdge);
                }

                Expect(edges.Count == 3 && edges[0] == (2_000UL, true) && edges[1] == (3_000UL, false)
                    && edges[2] == (4_000UL, true),
                    $"Expected FPUInterrupt edges at 2000, 3000 and 4000 ns, got {string.Join(", ", edges)}");
                Expect((cpu.GetRegister(5).RawValue & irq) == 0, "DZC alone leaves IRQ17 clear");
                Expect((cpu.GetRegister(6).RawValue & irq) == irq, "enabling DZC pends IRQ17");
                Expect((cpu.GetRegister(7).RawValue & irq) == 0, "ICPR clears IRQ17 with FPUIE disabled");
                Expect((cpu.GetRegister(8).RawValue & irq) == irq, "re-enabling DZC pends IRQ17 again");
                Expect((cpu.GetRegister(9).RawValue & divideByZero) != 0, "FPUIE writes preserve FPSCR.DZC");
            }

            public void CheckADCTriggerFromCPU(ADCTriggerWrite triggerWrite)
            {
                var cpu = (CortexM)machine["sysbus.cpu"];
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                var adc = (YuntuADC)machine["sysbus.adc0"];
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const ulong clockDividers = 0x4007c004, cimControl = 0x4007b000, adc0Clock = 0x4007d100, adc0 = 0x40040000;
                const int tmuADC0Trigger0 = 12;
                const ulong tmuADC0Source = 0x4004800c;
                const int inputPin = 5;
                const ulong inputControl = PinControlB + 4 * inputPin;
                const uint tmuInputPullUp = (6 << 8) | 3;
                bus.WriteDoubleWord(clockDividers, 0x00050501); // FIRC /6 /6 gives a 375 ns bus cycle.
                bus.WriteDoubleWord(cimControl, 0x10001); // Synchronize ADC0 to the bus.
                bus.WriteDoubleWord(TMUClock, 1);
                if(triggerWrite == ADCTriggerWrite.EnableClock)
                {
                    bus.WriteDoubleWord(tmuADC0Source, 1); // VDD is already selected when the guest enables the TMU.
                    bus.WriteDoubleWord(TMUClock, 0);
                }
                else if(triggerWrite == ADCTriggerWrite.EnablePadPullUp)
                {
                    gpiob.ReleaseExternalInput(inputPin);
                    SelectFunction(PinControlB, inputPin, 6);
                    bus.WriteDoubleWord(tmuADC0Source, 2); // PB5 is selected while its pull-up is disabled.
                }
                bus.WriteDoubleWord(adc0Clock, 0x201); // ADC0 runs from 12 MHz SIRC.
                bus.WriteDoubleWord(adc0 + 0x10, 12);
                bus.WriteDoubleWord(adc0 + 0x14, 1);
                bus.WriteDoubleWord(adc0 + 0xc, 0x800);
                bus.WriteByte(adc0 + 0x2c, 3);
                adc.SetSample(3, 0x523);
                bus.WriteDoubleWord(adc0 + 8, 5);
                RunFor(2000);

                cpu.PerformanceInMips = 100;
                var (triggerRegister, triggerValue) = triggerWrite switch
                {
                    ADCTriggerWrite.EnableClock => (TMUClock, 1u),
                    ADCTriggerWrite.EnablePadPullUp => (inputControl, tmuInputPullUp),
                    _ => (tmuADC0Source, 1u),
                };
                // A straight-line prefix makes an early MMIO write observable in virtual time.
                cpu.AssembleBlock(code, $@"
movw r0, #0x{triggerRegister & 0xffff:x}
movt r0, #0x{triggerRegister >> 16:x}
movw r1, #0x0500
movt r1, #0x2000
movw r4, #0x004c
movt r4, #0x4004
movw r2, #0x{triggerValue:x}
.rept 100
nop
.endr
str r2, [r0]
.rept 100
nop
.endr
ldr r3, [r4]
str r3, [r1]
.rept 75
nop
.endr
ldr r3, [r4]
str r3, [r1, #4]
b .
");
                bus.WriteDoubleWord(observations, uint.MaxValue);
                bus.WriteDoubleWord(observations + 4, uint.MaxValue);
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;

                var route = (GPIO)tmu.Connections[tmuADC0Trigger0];
                var routeEdges = new List<ulong>();
                var completions = new List<ulong>();
                ulong? start = null;
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordRoute(bool high)
                {
                    if(high)
                    {
                        routeEdges.Add(machine.ClockSource.CurrentValue.Ticks);
                    }
                }
                void RecordConversion(bool high)
                {
                    if(high)
                    {
                        completions.Add(machine.ClockSource.CurrentValue.Ticks);
                    }
                }

                route.AddStateChangedHook(RecordRoute);
                adc.ConversionComplete.AddStateChangedHook(RecordConversion);
                cpu.AddHook(code, RecordStart);
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(code, RecordStart);
                    route.RemoveStateChangedHook(RecordRoute);
                    adc.ConversionComplete.RemoveStateChangedHook(RecordConversion);
                }

                Expect(start.HasValue, "the core starts the Thumb program");
                Expect(routeEdges.Count == 1 && completions.Count == 1,
                    $"{triggerWrite} expected one routed edge and one ADC conversion, got {routeEdges.Count} edges and {completions.Count} conversions");
                var routeDelay = routeEdges[0] - start.Value;
                Expect(routeDelay >= TimeInterval.FromNanoseconds(1070).Ticks && routeDelay <= TimeInterval.FromNanoseconds(1080).Ticks,
                    $"{triggerWrite} changes the routed level at the guest write after 107 instructions, got {routeDelay} ticks from CPU start");
                Expect(completions[0] - routeEdges[0] == TimeInterval.FromNanoseconds(1625).Ticks,
                    "one bus cycle and fifteen ADC cycles follow the TMU route edge");
                Expect(bus.ReadDoubleWord(observations) == 0, "the guest sees no result before the conversion completes");
                Expect(bus.ReadDoubleWord(observations + 4) == 0x30523, "the guest reads the expected ADC result without polling status");
            }

            public void CheckStoreMultiple(bool throughPads)
            {
                const uint vectors = 0x20000000, code = 0x20000100, writeback = 0x20000500;
                const ulong clockDividers = 0x4007c004, cimControl = 0x4007b000, adc0Clock = 0x4007d100;
                const ulong gpioClock = 0x4007d044, pctrlbClock = 0x4007d04c;
                const uint mux3 = 0x4004800c, pb4Pcr = (uint)PinControlB + 16;
                const uint supplyHigh = 1, tmuInput0 = 2, tmuInput1 = 3;
                const uint tmuFunction = 6u << 8, pullDown = 2, pullUp = 3, highDrive = 1u << 6;
                const uint adc0Base = 0x40040000, adc1Base = 0x40041000;
                const int adc0Trigger0 = 12, adc1Trigger0 = 16;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                var target = throughPads ? (IBusPeripheral)machine["sysbus.pctrlb"] : tmu;
                var writeAddress = throughPads ? pb4Pcr : mux3;
                var firstOffset = throughPads ? 0x10L : 0x0cL;
                var firstValue = throughPads ? tmuFunction | pullUp : supplyHigh;
                var secondValue = throughPads ? tmuFunction | highDrive | pullUp : tmuInput0;
                var peripheralName = throughPads ? "PCTRLB" : "TMU";
                var registers = throughPads ? "PCR4 and PCR5" : "MUX3 and MUX4";
                var adc0 = (YuntuADC)machine["sysbus.adc0"];
                var adc1 = (YuntuADC)machine["sysbus.adc1"];
                var adc0Route = (GPIO)tmu.Connections[adc0Trigger0];
                var adc1Route = (GPIO)tmu.Connections[adc1Trigger0];

                bus.WriteDoubleWord(clockDividers, 0x00050501); // FIRC /6 /6 gives a 375 ns bus cycle.
                bus.WriteDoubleWord(cimControl, 0x50001); // Both ADCs synchronize to the bus.
                bus.WriteDoubleWord(TMUClock, 1);
                if(throughPads)
                {
                    bus.WriteDoubleWord(pctrlbClock, 1);
                    bus.WriteDoubleWord(gpioClock, 1);
                    gpiob.ReleaseExternalInput(4);
                    gpiob.ReleaseExternalInput(5);
                    bus.WriteDoubleWord(pb4Pcr, tmuFunction | pullDown);
                    bus.WriteDoubleWord(pb4Pcr + 4, tmuFunction | highDrive | pullDown);
                    bus.WriteDoubleWord(mux3, tmuInput1); // PB4 to ADC0.
                    bus.WriteDoubleWord(mux3 + 4, tmuInput0); // PB5 to ADC1.
                    Expect(!ReadPin(GPIOB, 4) && !ReadPin(GPIOB, 5), "the pad pull-downs hold both TMU inputs low");
                }
                else
                {
                    tmu.OnGPIO((int)tmuInput0, true);
                }
                ArmADC(adc0, adc0Base, adc0Clock, 3, 0x523);
                ArmADC(adc1, adc1Base, adc0Clock + 4, 5, 0x6ab);
                RunFor(2000);
                Expect(!adc0Route.IsSet && !adc1Route.IsSet, "neither ADC trigger is routed before the guest STMIA");

                cpu.PerformanceInMips = 100;
                cpu.AssembleBlock(code, $@"
cpsid i
movw r0, #0x{writeAddress & 0xffff:x}
movt r0, #0x{writeAddress >> 16:x}
movw r1, #0x{firstValue:x}
movw r2, #0x{secondValue:x}
movw r4, #0x{writeback & 0xffff:x}
movt r4, #0x{writeback >> 16:x}
.rept 100
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r4]
wfi
b .");
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                bus.WriteDoubleWord(writeback, uint.MaxValue);
                cpu.VectorTableOffset = vectors;

                var writes = new List<(long Offset, uint Value)>();
                var edges = new List<(int Route, bool High, ulong Time)>();
                var adc0Completions = new List<ulong>();
                var adc1Completions = new List<ulong>();
                ulong? start = null;
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordADC0Route(bool high) => edges.Add((adc0Trigger0, high, machine.ClockSource.CurrentValue.Ticks));
                void RecordADC1Route(bool high) => edges.Add((adc1Trigger0, high, machine.ClockSource.CurrentValue.Ticks));
                void RecordADC0Completion(bool high)
                {
                    if(high) adc0Completions.Add(machine.ClockSource.CurrentValue.Ticks);
                }
                void RecordADC1Completion(bool high)
                {
                    if(high) adc1Completions.Add(machine.ClockSource.CurrentValue.Ticks);
                }
                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value));
                    return value;
                }

                // The dispatch wrapper sees the write calls that reach the peripheral after any watchpoint retry.
                bus.SetHookBeforePeripheralWrite<uint>(target, RecordWrite);
                adc0Route.AddStateChangedHook(RecordADC0Route);
                adc1Route.AddStateChangedHook(RecordADC1Route);
                adc0.ConversionComplete.AddStateChangedHook(RecordADC0Completion);
                adc1.ConversionComplete.AddStateChangedHook(RecordADC1Completion);
                cpu.AddHook(code, RecordStart);
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(10_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookBeforePeripheralWrite<uint>(target, null);
                    cpu.RemoveHook(code, RecordStart);
                    adc0Route.RemoveStateChangedHook(RecordADC0Route);
                    adc1Route.RemoveStateChangedHook(RecordADC1Route);
                    adc0.ConversionComplete.RemoveStateChangedHook(RecordADC0Completion);
                    adc1.ConversionComplete.RemoveStateChangedHook(RecordADC1Completion);
                }

                Expect(writes.Count == 2, $"STMIA dispatches two {peripheralName} writes exactly once each, got {writes.Count}");
                Expect(writes[0] == (firstOffset, firstValue) && writes[1] == (firstOffset + 4, secondValue),
                    $"STMIA dispatches {registers} in order with distinct values, got {writes[0]} and {writes[1]}");
                var pointer = bus.ReadDoubleWord(writeback);
                Expect(pointer == writeAddress + 8, $"STMIA completes both writes and writes back 0x{writeAddress + 8:x}, got 0x{pointer:x}");
                Expect(bus.ReadDoubleWord(writeAddress) == firstValue && bus.ReadDoubleWord(writeAddress + 4) == secondValue,
                    $"STMIA leaves the expected values in {registers}");
                if(throughPads)
                {
                    Expect(ReadPin(GPIOB, 4) && ReadPin(GPIOB, 5), "the guest pull-ups raise both PB4 and PB5");
                }
                Expect(edges.Count == 2, $"STMIA produces exactly two route transitions, got {edges.Count}");
                Expect(edges[0].Route == adc0Trigger0 && edges[0].High && edges[1].Route == adc1Trigger0 && edges[1].High,
                    "the ADC0 rising edge occurs first, followed by the ADC1 rising edge");
                Expect(start.HasValue, "the core starts the Thumb program");
                var firstDelay = edges[0].Time - start.Value;
                Expect(firstDelay >= TimeInterval.FromNanoseconds(1070).Ticks && firstDelay <= TimeInterval.FromNanoseconds(1080).Ticks,
                    $"the first route changes at the guest STMIA after 107 instructions, got {firstDelay} ticks from CPU start");
                Expect(edges[1].Time == edges[0].Time,
                    $"both writes share the STMIA timestamp, got {edges[0].Time} and {edges[1].Time} ticks");
                Expect(adc0Completions.Count == 1 && adc1Completions.Count == 1,
                    $"each synchronized trigger completes exactly one ADC conversion, got {adc0Completions.Count} and {adc1Completions.Count}");
                var expectedCompletion = edges[0].Time + TimeInterval.FromNanoseconds(1625).Ticks;
                Expect(adc0Completions[0] == expectedCompletion && adc1Completions[0] == expectedCompletion,
                    $"both conversions finish after one bus synchronization cycle and fifteen ADC cycles, expected {expectedCompletion} ticks, got {adc0Completions[0]} and {adc1Completions[0]}");
                Expect(bus.ReadDoubleWord(adc0Base + 0x4c) == 0x30523 && bus.ReadDoubleWord(adc1Base + 0x4c) == 0x506ab,
                    "each ADC FIFO contains the result for its own selected channel");

                void ArmADC(YuntuADC adc, ulong address, ulong clock, byte channel, uint sample)
                {
                    bus.WriteDoubleWord(clock, 0x201); // 12 MHz SIRC.
                    bus.WriteDoubleWord(address + 0x10, 12);
                    bus.WriteDoubleWord(address + 0x14, 1);
                    bus.WriteDoubleWord(address + 0xc, 0x800);
                    bus.WriteByte(address + 0x2c, channel);
                    adc.SetSample(channel, sample);
                    bus.WriteDoubleWord(address + 8, 5);
                }
            }

            private void SelectFunction(ulong port, int pin, uint function) =>
                bus.WriteDoubleWord(port + 4u * (uint)pin, function << 8);

            private bool ReadPin(ulong port, int pin) =>
                (bus.ReadDoubleWord(port + 0x10) & (1u << pin)) != 0;

            private static void RunFor(ulong nanoseconds) =>
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Expect(bool condition, string message)
            {
                if(!condition)
                {
                    throw new RecoverableException(message);
                }
            }

            private const uint FPUInterruptEnable = 0x4007b010, TimerClockOptions = 0x4007b018, TimerOptions = 0x4007b01c;
            private const ulong PinControlA = 0x40012000, PinControlB = 0x40013000, PinControlC = 0x40014000;
            private const ulong PinControlD = 0x40015000, PinControlE = 0x40016000;
            private const ulong GPIOA = 0x40011000, GPIOB = 0x40011100, GPIOE = 0x40011400;
            private const ulong PTU0 = 0x40046000, PTU0Clock = 0x4007d118, TMUClock = 0x4007d120;
            private const ulong PadSourcesLow = 0x40048004, PadSourcesHigh = 0x40048008, PTU0Source = 0x40048038;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuGPIO gpioa, gpiob, gpioc, gpiod, gpioe;
        }
    }
}
