using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode
{
    public static class YuntuRCUTests
    {
        public static void CheckYuntuRCUResetPin(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new ResetFixture(machine);
            machine.MachineReset += fixture.OnReset;
            try
            {
                fixture.CheckPinFilter();
                fixture.CheckReprogrammedPinFilter();
                fixture.CheckOverlappingPinSources();
                Console.WriteLine("RESET_b filter checks passed");
                fixture.CheckResetCauses();
                fixture.CheckLowPowerAcknowledgeTimeout();
                fixture.CheckCoincidentLowVoltageAndPinReset();
                fixture.CheckPinOutput();
                fixture.CheckClockMonitor();
                fixture.CheckQualifiedClockLoss();
                fixture.CheckCoincidentClockMonitorAndLowPowerReset();
                fixture.CheckDebugReset();
                fixture.CheckPackageResetInput();
                fixture.CheckPackageResetOutput();
                Console.WriteLine("Simultaneous reset causes are reported together once");
                Environment.ExitCode = 0;
            }
            finally
            {
                machine.MachineReset -= fixture.OnReset;
            }
        }

        public static void CheckYuntuRCUCoincidentReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new ResetFixture(machine);
            machine.MachineReset += fixture.OnReset;
            try
            {
                fixture.CheckCoincidentReset();
            }
            finally
            {
                machine.MachineReset -= fixture.OnReset;
            }
            Console.WriteLine("A simultaneous software reset and RESET_b pulse report both causes once");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPCUHighVoltage(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            cpu.IsHalted = true;

            const uint pcuBase = 0x4007e000;
            const uint stickyStatus = pcuBase;
            const uint status = pcuBase + 4;
            const uint mirror = 0x800;
            const uint mirroredStatus = status + mirror;
            const uint interruptEnable = pcuBase + 8;
            const uint control = pcuBase + 12;
            const uint powerOn = 1u << 31;
            const uint vdd11 = 1u << 19;
            const uint vdd25 = 1u << 11;
            const uint vdd = 1u << 3;
            const uint goNoGo11 = 1u << 23;
            const uint goNoGo25 = 1u << 15;
            const uint statusDefaults = 0x03000000;
            const uint pcuIrq = 1u << 20;
            const uint nvicPending = 0xe000e200;
            const uint nvicClearPending = 0xe000e280;
            const uint sramPattern = 0x83fa42d9;
            var sramAddresses = new uint[] { 0x1fff0000, 0x1fffc000, 0x20000000, 0x2000fffc };

            void SeedSram()
            {
                foreach(var address in sramAddresses)
                {
                    bus.WriteDoubleWord(address, sramPattern);
                }
            }

            Equal(powerOn, bus.ReadDoubleWord(stickyStatus), "power-on reset sets SSTS.PORF");
            Equal(powerOn, bus.ReadDoubleWord(stickyStatus + mirror), "the PCU mirror reports the same power-on flag");
            Equal(statusDefaults, bus.ReadDoubleWord(status), "PCU live status starts nominal");
            Equal(statusDefaults, bus.ReadDoubleWord(mirroredStatus), "mirrored PCU.STS starts nominal");
            CheckRegisterFile(bus, cleared: true);
            SeedRegisterFile(bus);
            SeedSram();
            pcu.OnGPIO(1, true);
            Equal(statusDefaults | vdd11, bus.ReadDoubleWord(status), "STS reports the active VDD11 detector");
            Equal(statusDefaults | vdd11, bus.ReadDoubleWord(mirroredStatus), "mirrored PCU.STS reports active VDD11");
            bus.WriteDoubleWord(status, 0);
            Equal(statusDefaults | vdd11, bus.ReadDoubleWord(status), "STS is read-only");
            pcu.OnGPIO(1, false);
            Equal(statusDefaults, bus.ReadDoubleWord(status), "STS follows the detector deassertion");
            Equal(statusDefaults, bus.ReadDoubleWord(mirroredStatus), "mirrored PCU.STS follows the detector deassertion");
            Equal(powerOn | vdd11, bus.ReadDoubleWord(stickyStatus), "SSTS latches the VDD11 event");
            Expect(!pcu.IRQ.IsSet, "the PCU interrupt starts masked");
            Equal(0, bus.ReadDoubleWord(nvicPending) & pcuIrq, "masked HVD does not pend IRQ 20");

            bus.WriteDoubleWord(interruptEnable, vdd11 | vdd25);
            Equal(vdd11 | vdd25, bus.ReadDoubleWord(interruptEnable + mirror), "the mirror reads the primary INTE mask");
            Expect(pcu.IRQ.IsSet, "INTE unmasks a latched event");
            Equal(pcuIrq, bus.ReadDoubleWord(nvicPending) & pcuIrq, "PCU routes to NVIC IRQ 20");
            pcu.OnGPIO(2, true);
            pcu.OnGPIO(3, true);
            Equal(statusDefaults | vdd25 | vdd, bus.ReadDoubleWord(status), "STS reports active detectors independently");
            Equal(statusDefaults | vdd25 | vdd, bus.ReadDoubleWord(mirroredStatus), "mirrored PCU.STS reports active VDD25 and VDD");
            pcu.OnGPIO(2, false);
            pcu.OnGPIO(3, false);
            Equal(powerOn | vdd11 | vdd25 | vdd, bus.ReadDoubleWord(stickyStatus), "SSTS latches all three events");
            bus.WriteDoubleWord(stickyStatus + mirror, vdd11);
            Equal(powerOn | vdd25 | vdd, bus.ReadDoubleWord(stickyStatus), "SSTS W1C clears only selected flags");
            Expect(pcu.IRQ.IsSet, "another enabled event keeps the shared IRQ asserted");
            bus.WriteDoubleWord(interruptEnable + mirror, 0);
            Equal(0, bus.ReadDoubleWord(interruptEnable), "the mirrored INTE write disables both sources");
            Expect(!pcu.IRQ.IsSet, "INTE can mask a pending event without clearing its flag");
            bus.WriteDoubleWord(interruptEnable, vdd25);
            Expect(pcu.IRQ.IsSet, "re-enabling an uncleared flag reasserts the PCU interrupt");
            bus.WriteDoubleWord(stickyStatus, vdd25);
            Equal(powerOn | vdd, bus.ReadDoubleWord(stickyStatus), "unrelated sticky flags survive W1C");
            Expect(!pcu.IRQ.IsSet, "a masked detector does not maintain the IRQ");
            bus.WriteDoubleWord(nvicClearPending, pcuIrq);
            Equal(0, bus.ReadDoubleWord(nvicPending) & pcuIrq, "NVIC can clear the inactive PCU interrupt");
            bus.WriteDoubleWord(stickyStatus, powerOn | vdd);
            Equal(0, bus.ReadDoubleWord(stickyStatus), "SSTS.PORF and HVD50F are W1C");

            RunFor(10_000);
            Equal(1, bus.ReadDoubleWord(RcuBase), "HVDRE disabled leaves the reset cause unchanged");
            const uint highVoltageResetEnable = 1u << 15;
            bus.WriteDoubleWord(control + mirror, highVoltageResetEnable);
            Equal(highVoltageResetEnable, bus.ReadDoubleWord(control), "the mirrored CTRL write enables HVD reset");
            Equal(highVoltageResetEnable, bus.ReadDoubleWord(control + mirror), "the mirrored CTRL reads HVDRE before reset");
            bus.WriteDoubleWord(interruptEnable, goNoGo11 | goNoGo25);
            Equal(0, bus.ReadDoubleWord(interruptEnable), "Go/NoGo has no bits in INTE");
            pcu.OnGPIO(4, true);
            pcu.OnGPIO(4, false);
            Equal(goNoGo11, bus.ReadDoubleWord(stickyStatus), "VDD11 NoGo event latches its own SSTS flag");
            pcu.OnGPIO(5, true);
            pcu.OnGPIO(5, false);
            Equal(goNoGo11 | goNoGo25, bus.ReadDoubleWord(stickyStatus), "VDD25 NoGo event latches independently");
            Equal(statusDefaults, bus.ReadDoubleWord(status), "Go/NoGo leaves the live high-voltage status unchanged");
            bus.WriteDoubleWord(stickyStatus, goNoGo11);
            Equal(goNoGo25, bus.ReadDoubleWord(stickyStatus), "W1C clears only the selected NoGo event");
            pcu.OnGPIO(4, true);
            pcu.OnGPIO(4, false);
            RunFor(10_000);
            Equal(1, bus.ReadDoubleWord(RcuBase), "HVDRE leaves Go/NoGo events outside the reset path");
            Expect(!pcu.IRQ.IsSet, "Go/NoGo events do not assert the PCU IRQ");
            bus.WriteDoubleWord(RcuBase, 1);

            Action<IMachine> haltOnReset = _ => cpu.IsHalted = true;
            machine.MachineReset += haltOnReset;
            try
            {
                pcu.OnGPIO(1, true);
                pcu.OnGPIO(1, false);
                RunFor(10_000);
            }
            finally
            {
                machine.MachineReset -= haltOnReset;
            }
            Equal(1u << 20, bus.ReadDoubleWord(RcuBase), "HVDRE makes an HVD event reset the MCU and set RSSR.HVD");
            Equal(0, bus.ReadDoubleWord(control), "HVDRE clears on reset");
            Equal(0, bus.ReadDoubleWord(control + mirror), "the mirrored CTRL also resets");
            Equal(goNoGo11 | goNoGo25, bus.ReadDoubleWord(stickyStatus), "an HVD reset retains Go/NoGo without setting PORF");
            Expect(!pcu.IRQ.IsSet, "reset clears the maskable PCU interrupt");
            CheckRegisterFile(bus);
            foreach(var address in sramAddresses)
            {
                Equal(sramPattern, bus.ReadDoubleWord(address), $"HVD reset retains SRAM at {address:x}");
            }
            Console.WriteLine("PCU overvoltage detector, IRQ and reset checks passed");
            machine.Reset();
            Equal(powerOn, bus.ReadDoubleWord(stickyStatus), "power-on reset clears Go/NoGo status and sets PORF");
            CheckRegisterFile(bus, cleared: true);
            SeedRegisterFile(bus);
            SeedSram();
            Console.WriteLine("PCU Go/NoGo status and reset retention checks passed");

            bus.WriteDoubleWord(stickyStatus, powerOn);
            bus.WriteDoubleWord(RcuBase, 1);
            bus.WriteDoubleWord(RcuBase + 4, 0x20000);
            pcu.OnGPIO(5, true);
            pcu.OnGPIO(5, false);
            pcu.OnGPIO(6, false);
            RunFor(10_000);
            Equal(0, bus.ReadDoubleWord(RcuBase), "inactive LVD input leaves RSSR clear");

            machine.MachineReset += haltOnReset;
            try
            {
                pcu.OnGPIO(6, true);
                RunFor(10_000);
            }
            finally
            {
                machine.MachineReset -= haltOnReset;
            }
            Equal(1, bus.ReadDoubleWord(RcuBase), "LVD sets the shared RSSR.POR_LVD reset cause");
            Equal(0x2ff00, bus.ReadDoubleWord(RcuBase + 4), "LVD resets RPFR");
            Equal(goNoGo25, bus.ReadDoubleWord(stickyStatus), "LVD preserves the Go/NoGo flag and leaves PORF clear");
            CheckRegisterFile(bus);
            foreach(var address in sramAddresses)
            {
                Equal(0, bus.ReadDoubleWord(address), $"LVD discards SRAM at {address:x}");
            }
            Console.WriteLine("PCU low-voltage reset is distinct from cold POR");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPCUSupply(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var bus = machine.SystemBus;
            const uint nominal = 3300, hysteresis = 20, sram = 0x20000000;
            var resets = 0u;
            cpu.IsHalted = true;
            machine.MachineReset += OnReset;
            try
            {
                pcu.SetVDDMillivolts(nominal);
                CheckDip(2800, 1701, por: false);
                CheckDip(2800, 1700, por: true);
                CheckDip(2800, 2700, por: false, pinFirst: true);
                CheckDip(2800, 0, por: true, pinFirst: false);
                // A Monitor reset between the crossing and its synchronized callback cannot restore VDD.
                pcu.SetVDDMillivolts(2700);
                machine.Reset();
                var beforeRelease = resets;
                RunFor(10_000);
                Expect(!cpu.Clocked && resets == beforeRelease, "a machine reset cannot release the CPU at 2700 mV");
                pcu.SetVDDMillivolts(2820);
                RunFor(10_000);
                Expect(cpu.Clocked && resets == beforeRelease + 1 && !rcu.WasPowerOnReset,
                    "the pending low-voltage cause survives a machine reset");

                pcu.SetResetThresholdsMillivolts(1300, 2700);
                CheckDip(2700, 1301, por: false);
                CheckDip(2700, 1300, por: true);
                pcu.SetResetThresholdsMillivolts(2100, 2900);
                CheckDip(2900, 2101, por: false);
                CheckDip(2900, 2100, por: true);
            }
            finally
            {
                machine.MachineReset -= OnReset;
            }
            Console.WriteLine("PCU supply thresholds, hysteresis, RESET_b overlap and reset retention verified");
            Environment.ExitCode = 0;

            void OnReset(IMachine _)
            {
                cpu.IsHalted = true;
                resets++;
            }

            void CheckDip(uint lvd, uint minimum, bool por, bool? pinFirst = null)
            {
                var before = resets;
                var recovery = lvd + hysteresis;
                var context = $"LVD={lvd} mV, minimum={minimum} mV";
                rcu.WriteDoubleWord(0, uint.MaxValue);
                SeedRegisterFile(bus);
                bus.WriteDoubleWord(sram, RegisterFilePattern);
                pcu.SetVDDMillivolts(lvd + 1);
                RunFor(10_000);
                Expect(cpu.Clocked && resets == before, $"{context}: CPU runs just above the falling threshold");
                Equal(RegisterFilePattern, bus.ReadDoubleWord(sram), $"{context}: initial SRAM marker");

                // In overlapping cases release the first asserted source while the other still holds reset.
                if(pinFirst == true) HoldPin(false);
                pcu.SetVDDMillivolts(lvd);
                CheckHeld();
                if(pinFirst == false) HoldPin(false);
                pcu.SetVDDMillivolts(minimum);
                CheckHeld();
                pcu.SetVDDMillivolts(recovery - 1);
                CheckHeld();
                if(pinFirst == true) HoldPin(true);
                pcu.SetVDDMillivolts(recovery);
                if(por) CheckHeld(PowerOnDelayNs - 1);
                if(pinFirst == false)
                {
                    // RESET_b outlasts the POR delay. Its release must not restart the delay.
                    CheckHeld();
                    rcu.SetResetPin(true);
                }
                RunFor(por ? 1ul : 10_000ul);
                Equal(recovery, pcu.VDDMillivolts, $"{context}: reset preserves the external supply");
                Expect(cpu.Clocked && resets == before + 1, $"{context}: the last release restarts the CPU once");
                Equal(pinFirst.HasValue ? 3u : 1u, rcu.ReadDoubleWord(0), $"{context}: RSSR");
                Expect(rcu.WasPowerOnReset == por, $"{context}: the lowest voltage determines the reset source");
                CheckRegisterFile(bus, cleared: por);
                Equal(0, bus.ReadDoubleWord(sram), $"{context}: SRAM is cleared");
                pcu.SetVDDMillivolts(nominal);
                RunFor(100_000);
                Equal(before + 1, resets, $"{context}: stable supply does not repeat the reset");

                void HoldPin(bool high)
                {
                    rcu.SetResetPin(high);
                    CheckHeld();
                }

                void CheckHeld(ulong duration = 10_000)
                {
                    RunFor(duration);
                    Expect(!cpu.Clocked && resets == before && rcu.ReadDoubleWord(0) == 0,
                        $"{context}: reset must remain asserted at {pcu.VDDMillivolts} mV");
                }
            }
        }

        public static void CheckYuntuPCUPowerOnTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var resets = 0;
            cpu.IsHalted = true;
            machine.MachineReset += OnReset;
            try
            {
                rcu.RequestPowerOnReset();
                CheckRestart("an already qualified digital POR has no supply delay");

                pcu.SetVDDMillivolts(1700);
                CheckHeld(10_000, "the POR threshold stops the core");
                pcu.SetVDDMillivolts(2819);
                CheckHeld(PowerOnDelayNs, "the delay cannot start below the rising LVD threshold");
                pcu.SetVDDMillivolts(2820);
                CheckHeld(100_000, "the first recovery starts the POR delay");
                pcu.SetVDDMillivolts(2820);
                CheckHeld(100_000, "repeating the recovered voltage keeps the core stopped");
                pcu.SetVDDMillivolts(2819);
                CheckHeld(PowerOnDelayNs - 200_000 - 1, "POR still holds one nanosecond before release");
                CheckRestart("hysteresis preserves the original 350 us deadline");

                pcu.SetVDDMillivolts(0);
                CheckHeld(10_000, "a new supply loss stops the core");
                pcu.SetVDDMillivolts(2820);
                CheckHeld(PowerOnDelayNs - 2, "the second POR delay is still active");
                pcu.SetVDDMillivolts(2800);
                CheckHeld(1, "a drop to the LVD threshold cancels the delay");
                pcu.SetVDDMillivolts(2820);
                CheckHeld(1, "the previous deadline cannot release the core");
                CheckHeld(PowerOnDelayNs - 2, "recovery requires a full new POR delay");
                CheckRestart("the new 350 us deadline releases the core once");
            }
            finally
            {
                machine.MachineReset -= OnReset;
            }
            Console.WriteLine("PCU power-on delay, hysteresis and restart timing verified");
            Environment.ExitCode = 0;

            void OnReset(IMachine _)
            {
                cpu.IsHalted = true;
                resets++;
            }

            void CheckHeld(ulong duration, string description)
            {
                RunFor(duration);
                Expect(!cpu.Clocked && resets == 0, description);
            }

            void CheckRestart(string description)
            {
                RunFor(1);
                Expect(cpu.Clocked && resets == 1 && rcu.WasPowerOnReset, description);
                resets = 0;
            }
        }

        public static void CheckYuntuPCUSupplyRamp(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var resets = 0;
            cpu.IsHalted = true;
            machine.MachineReset += OnReset;
            try
            {
                pcu.SetVDDMillivolts(5000);
                pcu.RampVDDMillivolts(0, 1001);
                RunFor(440_439);
                Expect(cpu.Clocked && resets == 0, "the falling ramp has not yet reached LVD");
                RunFor(1);
                Equal(2800, pcu.VDDMillivolts, "falling LVD crossing at 440440 ns");
                Expect(!cpu.Clocked && resets == 0, "LVD stops the core at the crossing");
                RunFor(60_060);
                Equal(2500, pcu.VDDMillivolts, "voltage halfway through the falling ramp");
                pcu.RampVDDMillivolts(3500, 100);
                RunFor(31_999);
                Expect(!cpu.Clocked && resets == 0, "the reversed ramp has not yet reached LVD recovery");
                RunFor(1);
                Equal(2820, pcu.VDDMillivolts, "rising LVD crossing after 32000 ns");
                Expect(cpu.Clocked && resets == 1 && !rcu.WasPowerOnReset, "reversing above POR gives one LVD reset");
                RunFor(68_000);
                Equal(3500, pcu.VDDMillivolts, "the rising ramp continues through reset");
                RunFor(410_000);
                Equal(3500, pcu.VDDMillivolts, "the replaced ramp cannot restore its old target");
                Expect(cpu.Clocked && resets == 1, "the replaced ramp produces no late reset");

                // The 1700 mV crossing is at 514285.714... ns, independent of display rounding.
                InterruptFall(514_285, por: false);
                InterruptFall(514_286, por: true);

                var beforeReversal = resets;
                pcu.SetVDDMillivolts(3000);
                pcu.RampVDDMillivolts(2000, 1000);
                RunFor(200_500);
                Expect(!cpu.Clocked && resets == beforeReversal, "LVD holds the core at 2799.5 mV");
                pcu.RampVDDMillivolts(2840, 81);
                RunFor(40_999);
                Expect(!cpu.Clocked && resets == beforeReversal, "reversal preserves the fractional millivolt before recovery");
                RunFor(1);
                Equal(2820, pcu.VDDMillivolts, "recovery from 2799.5 mV reaches 2820 mV after 41000 ns");
                Expect(cpu.Clocked && resets == beforeReversal + 1 && !rcu.WasPowerOnReset,
                    "fractional reversal gives one LVD reset");
            }
            finally
            {
                machine.MachineReset -= OnReset;
            }
            Console.WriteLine("PCU supply ramp reversal and fractional POR crossing verified");
            Environment.ExitCode = 0;

            void OnReset(IMachine _)
            {
                cpu.IsHalted = true;
                resets++;
            }

            void InterruptFall(ulong elapsed, bool por)
            {
                var before = resets;
                pcu.RampVDDMillivolts(0, 1000);
                RunFor(elapsed);
                Expect(!cpu.Clocked && resets == before, $"LVD holds the core at {elapsed} ns");
                pcu.SetVDDMillivolts(3500);
                if(por)
                {
                    RunFor(PowerOnDelayNs - 1);
                    Expect(!cpu.Clocked && resets == before, "crossing POR requires the full power-on delay");
                }
                RunFor(1);
                Expect(cpu.Clocked && resets == before + 1 && rcu.WasPowerOnReset == por,
                    $"interrupting the ramp at {elapsed} ns gives POR={por}");
            }
        }

        public static void CheckYuntuPCUInterruptTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20001000, entry = vectors + 0x100, vdd = 1u << 3;
            const uint monitorClock = 0x4007d1c4, monitorControl = 0x40071000, monitor0 = monitorControl + 0x10;
            const uint monitorEnabled = 1u << 31, pcuIRQ = 20;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var monitor = (YuntuINTM)machine["sysbus.intm"];
            bus.WriteDoubleWord(monitorClock, 1);
            bus.WriteDoubleWord(monitor0, monitorEnabled | pcuIRQ);
            bus.WriteDoubleWord(monitor0 + 4, 11); // 12 slow-bus cycles at 24 MHz, 500 ns after the first assertion.
            bus.WriteDoubleWord(monitorControl, 1);
            pcu.OnGPIO(3, true);
            pcu.OnGPIO(3, false);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            // Alternate the INTE windows, then clear the latched detector through mirrored SSTS.
            cpu.AssembleBlock(entry, $@"
movw r0, #0xe000
movt r0, #0x4007
movs r1, #{vdd}
movs r2, #0
str r1, [r0, #0x808]
.rept 3
nop
.endr
str r2, [r0, #8]
.rept 3
nop
.endr
str r1, [r0, #8]
.rept 3
nop
.endr
str r1, [r0, #0x800]
wfi
b .");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            var edges = new List<(bool Level, ulong Time)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            ulong? overflow = null;
            void RecordEdge(bool level) => edges.Add((level, machine.ClockSource.CurrentValue.Ticks - start));
            void RecordOverflow(bool level)
            {
                if(level) overflow ??= machine.ClockSource.CurrentValue.Ticks - start;
            }
            pcu.IRQ.AddStateChangedHook(RecordEdge);
            monitor.IRQ.AddStateChangedHook(RecordOverflow);
            try
            {
                cpu.IsHalted = false;
                RunFor(5_000);
            }
            finally
            {
                cpu.IsHalted = true;
                pcu.IRQ.RemoveStateChangedHook(RecordEdge);
                monitor.IRQ.RemoveStateChangedHook(RecordOverflow);
            }
            Expect(edges.Count == 4, $"each of the four PCU writes must change IRQ20 once, observed {edges.Count} edges");
            for(var i = 0; i < edges.Count; ++i)
            {
                var expected = (ulong)(i + 1) * 400;
                Expect(edges[i] == (i % 2 == 0, expected),
                    $"IRQ20 edge {i + 1} after {expected} ns, observed {edges[i]}");
            }
            Equal(0, bus.ReadDoubleWord(0x4007e000) & vdd, "the final write clears the latched detector");
            Expect(overflow == 900, $"INTM must assert IRQ158 at 900 ns between INTE writes, observed {overflow} ns");
            Equal(110, bus.ReadDoubleWord(monitor0 + 8), "INTM counts 4.6 us from the first IRQ20 assertion");
            Console.WriteLine("PCU IRQ20 follows the guest INTE and SSTS writes in both windows");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPCUStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20001000, entry = vectors + 0x100;
            const uint pcuBase = 0x4007e000, mirror = pcuBase + 0x800;
            const uint vdd = 1u << 3, vdd25 = 1u << 11, powerOn = 1u << 31, fastRecovery = 1u << 8;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            pcu.OnGPIO(3, true);
            pcu.OnGPIO(3, false);
            pcu.OnGPIO(2, true);
            pcu.OnGPIO(2, false);
            bus.WriteDoubleWord(pcuBase + 8, vdd);
            Expect(pcu.IRQ.IsSet, "the latched VDD event asserts IRQ20 while VDD25 is masked");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.AssembleBlock(entry, $@"
movw r0, #{mirror & 0xffff}
movt r0, #{mirror >> 16}
movs r1, #{vdd}
movs r2, #0
movw r3, #{vdd25}
movw r4, #{fastRecovery}
stmia.w r0!, {{r1-r4}}
wfi
b .");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // Replaying the SSTS write would leave the same flags and IRQ edges.
            var writes = new List<(long Offset, uint Value)>();
            var edges = new List<(bool Level, ulong Time)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }
            void RecordEdge(bool level) => edges.Add((level, machine.ClockSource.CurrentValue.Ticks - start));
            bus.SetHookBeforePeripheralWrite<uint>(pcu, RecordWrite);
            pcu.IRQ.AddStateChangedHook(RecordEdge);
            try
            {
                cpu.IsHalted = false;
                RunFor(2_000);
            }
            finally
            {
                cpu.IsHalted = true;
                pcu.IRQ.RemoveStateChangedHook(RecordEdge);
                bus.SetHookBeforePeripheralWrite<uint>(pcu, null);
            }
            Expect(writes.SequenceEqual(new (long, uint)[] { (0, vdd), (4, 0), (8, vdd25), (12, fastRecovery) }),
                $"STMIA must write SSTS, STS, INTE and CTRL once in order, observed {string.Join(", ", writes)}");
            Expect(edges.Count == 2 && edges[0] == (false, 600UL) && edges[1] == (true, 600UL),
                $"IRQ20 must fall on SSTS and rise on INTE at 600 ns, observed {string.Join(", ", edges)}");
            Equal(mirror + 16, (uint)cpu.GetRegister(0).RawValue, "STMIA advances the base by four words");
            Equal(powerOn | vdd25, bus.ReadDoubleWord(pcuBase), "SSTS retains PORF and the VDD25 event");
            Equal(0x03000000, bus.ReadDoubleWord(pcuBase + 4), "STS ignores the second store");
            Equal(vdd25, bus.ReadDoubleWord(pcuBase + 8), "INTE enables only VDD25");
            Equal(fastRecovery, bus.ReadDoubleWord(pcuBase + 12), "CTRL accepts fast recovery");
            Console.WriteLine("PCU mirrored STMIA writes each register once and switches IRQ20 sources at 600 ns");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPCUInterrupt(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20001000, entry = vectors + 0x100, irqHandler = vectors + 0x200, snapshot = 0x20000100;
            const uint vdd25 = 1u << 11, vdd = 1u << 3, powerOn = 1u << 31;
            const int irq = 20;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 4 * (16 + irq), irqHandler | 1);
            cpu.AssembleBlock(entry, @"
ldr r0, =0x4007e808
movw r1, #0x808
str r1, [r0]
ldr r0, =0xe000e100
mov.w r1, #0x100000
str r1, [r0]
ldr r0, =0x20000100
movs r1, #1
str r1, [r0, #24]
wfi
str r1, [r0, #20]
b .");
            cpu.AssembleBlock(irqHandler, @"
ldr r0, =0x4007e000
ldr r3, =0x20000100
ldr r1, [r0]
str r1, [r3]
ldr r1, [r0, #4]
str r1, [r3, #4]
movw r1, #0x800
str r1, [r0, #0x800]
ldr r1, [r0]
str r1, [r3, #8]
movs r1, #8
str r1, [r0]
ldr r1, [r0, #0x800]
str r1, [r3, #12]
ldr r1, [r3, #16]
adds r1, #1
str r1, [r3, #16]
bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            RunFor(100_000);
            Equal(1, bus.ReadDoubleWord(snapshot + 24), "guest enables IRQ20 and reaches WFI");
            Equal(vdd25 | vdd, bus.ReadDoubleWord(0x4007e008), "the guest enabled IRQ20 through the PCU mirror");
            Equal(0, bus.ReadDoubleWord(snapshot + 20), "guest waits for the PCU interrupt");

            var releaseCount = 0;
            uint stickyAtIRQRelease = 0;
            void ObserveIRQ(bool asserted)
            {
                if(!asserted)
                {
                    releaseCount++;
                    stickyAtIRQRelease = pcu.ReadDoubleWord(0);
                }
            }
            pcu.IRQ.AddStateChangedHook(ObserveIRQ);
            try
            {
                pcu.OnGPIO(2, true);
                pcu.OnGPIO(3, true);
                pcu.OnGPIO(2, false);
                RunFor(100_000);
                Equal(powerOn | vdd25 | vdd, bus.ReadDoubleWord(snapshot), "ISR reads both sticky detector flags");
                Equal(vdd, bus.ReadDoubleWord(snapshot + 4) & (vdd25 | vdd), "ISR sees only the still-asserted detector in STS");
                Equal(powerOn | vdd, bus.ReadDoubleWord(snapshot + 8), "first guest W1C preserves the second event");
                Equal(powerOn, bus.ReadDoubleWord(snapshot + 12), "second guest W1C clears the remaining event");
                Equal(1, (uint)releaseCount, "PCU IRQ20 releases once");
                Equal(powerOn, stickyAtIRQRelease, "IRQ20 stays asserted through the first acknowledgement");
                Equal(1, bus.ReadDoubleWord(snapshot + 16), "the guest handles IRQ20 exactly once");
                Equal(1, bus.ReadDoubleWord(snapshot + 20), "guest resumes at the instruction after WFI");
                Equal(1, bus.ReadDoubleWord(RcuBase), "handling IRQ20 preserves the original POR reset cause");
            }
            finally
            {
                pcu.IRQ.RemoveStateChangedHook(ObserveIRQ);
            }
            Console.WriteLine("PCU IRQ20 resumes guest WFI and releases after both acknowledgements");
            Environment.ExitCode = 0;
        }

        internal static void LoadResetHandler(IMachine machine, string instructions = DeepSleepHandler)
        {
            // POR clears all SRAM. The reset vectors and the handler must survive it.
            var cpu = (CortexM)machine["sysbus.cpu"];
            var efm = (YuntuEFM)machine["sysbus.efm"];
            var flash = new byte[((YuntuProgramFlash)machine["sysbus.programFlash"]).Size];
            Array.Fill(flash, byte.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(flash, 0x20003000);
            BinaryPrimitives.WriteUInt32LittleEndian(flash.AsSpan(4), ResetCode | 1);
            var code = cpu.Assembler.AssembleBlock(ResetCode, instructions, cpu.AllLLVMTriples.Single(), false);
            code.CopyTo(flash, (int)ResetCode);
            var path = TemporaryFilesManager.Instance.GetTemporaryFile("rcu-pflash.bin");
            File.WriteAllBytes(path, flash);
            efm.LoadProgramFlash(path);
            cpu.VectorTableOffset = 0;
        }

        public static void CheckYuntuRCUPowerOn(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var bus = machine.SystemBus;
            const uint snapshot = 0x20002000;
            const uint pcuStatus = 0x4007e000, sxoscControl = 0x4007c01c;
            const uint watchdogReset = 1u << 18, softwareReset = 1u << 8, porLvdReset = 1;
            const uint powerOnFlag = 1u << 31, goNoGo11 = 1u << 23, sxoscEnable = 1;
            const uint sramPattern = 0x83fa42d9;
            var observed = new uint[] { RcuBase, pcuStatus, sxoscControl, 0x1fff0000, 0x1fffc000, 0x20000000, 0x2000fffc };

            // The reset handler reads the reset status, clock state and each SRAM bank from guest instructions.
            var readout = string.Concat(observed.Select((address, index) =>
                $"ldr r1, =0x{address:x}\nldr r2, [r1]\nstr r2, [r0, #{index * sizeof(uint)}]\n"));
            var readyOffset = observed.Length * sizeof(uint);
            var snapshotReady = snapshot + (uint)readyOffset;
            var emptySnapshot = new byte[readyOffset + sizeof(uint)];
            LoadResetHandler(machine, $"ldr r0, =0x{snapshot:x}\n{readout}movs r2, #1\nstr r2, [r0, #{readyOffset}]\nb .");
            var resets = 0;
            void CountReset(IMachine _)
            {
                resets++;
                bus.WriteBytes(emptySnapshot, snapshot);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
            }

            void SeedWarmState()
            {
                foreach(var address in observed.Skip(3))
                {
                    bus.WriteDoubleWord(address, sramPattern);
                }
                bus.WriteDoubleWord(pcuStatus, powerOnFlag);
                pcu.OnGPIO(4, true);
                pcu.OnGPIO(4, false);
                bus.WriteDoubleWord(sxoscControl, sxoscEnable);
            }

            void CheckSnapshot(uint cause, uint powerStatus, uint oscillator, uint memory)
            {
                Equal(cause, bus.ReadDoubleWord(RcuBase), "the RCU exposes the expected reset cause after the reset event");
                Expect(bus.ReadDoubleWord(snapshotReady) == 1,
                    $"the guest completes the reset snapshot, PC={cpu.PC}, SP={cpu.SP}, clocked={cpu.Clocked}, " +
                    $"time sink enabled={cpu.TimeHandle.Enabled}, vector=0x{bus.ReadDoubleWord(4):x}, " +
                    $"first instruction=0x{bus.ReadDoubleWord(ResetCode):x}, live RSSR=0x{bus.ReadDoubleWord(RcuBase):x}");
                Equal(cause, bus.ReadDoubleWord(snapshot), "the guest reads the expected RSSR cause");
                Equal(powerStatus, bus.ReadDoubleWord(snapshot + 4), "the guest reads the expected PCU sticky status");
                Equal(oscillator, bus.ReadDoubleWord(snapshot + 8), "the guest reads the expected SXOSC configuration");
                for(var index = 3; index < observed.Length; index++)
                {
                    Equal(memory, bus.ReadDoubleWord(snapshot + (uint)index * sizeof(uint)),
                        $"the guest reads the expected SRAM at 0x{observed[index]:x}");
                }
            }

            void RunReset(Action request)
            {
                cpu.IsHalted = true;
                request();
                RunFor(20_000);
                // The first run may end on the synchronization point that applied the reset.
                RunFor(20_000);
            }

            machine.MachineReset += CountReset;
            try
            {
                SeedWarmState();
                SeedRegisterFile(bus);
                Equal(porLvdReset, bus.ReadDoubleWord(RcuBase), "the initial POR is still unacknowledged");
                RunReset(() => rcu.OnGPIO(1, true));
                Equal(1, (uint)resets, "a watchdog request resets the CPU once");
                CheckSnapshot(watchdogReset | porLvdReset, goNoGo11, sxoscEnable, sramPattern);
                Expect(!rcu.WasPowerOnReset && rcu.WasInternalReset, "a retained POR flag does not make a watchdog reset cold");
                CheckRegisterFile(bus);
                bus.WriteDoubleWord(RcuBase, porLvdReset);
                Equal(watchdogReset, bus.ReadDoubleWord(RcuBase), "acknowledging POR_LVD leaves WDG set");

                RunReset(() => rcu.OnGPIO(0, true));
                Equal(2, (uint)resets, "a software request resets the CPU once");
                CheckSnapshot(softwareReset | watchdogReset, goNoGo11, sxoscEnable, sramPattern);
                CheckRegisterFile(bus);
                bus.WriteDoubleWord(RcuBase, watchdogReset);
                Equal(softwareReset, bus.ReadDoubleWord(RcuBase), "acknowledging WDG leaves SW set");

                RunReset(rcu.RequestPowerOnReset);
                Equal(3, (uint)resets, "an explicit power-on event resets the CPU once");
                CheckSnapshot(porLvdReset, powerOnFlag, 0, 0);
                CheckRegisterFile(bus, cleared: true);

                SeedWarmState();
                bus.WriteDoubleWord(RcuBase, porLvdReset);
                RunReset(() =>
                {
                    rcu.OnGPIO(0, true);
                    rcu.RequestPowerOnReset();
                });
                Equal(4, (uint)resets, "coincident software and power-on requests cause one reset");
                CheckSnapshot(softwareReset | porLvdReset, powerOnFlag, 0, 0);
            }
            finally
            {
                machine.MachineReset -= CountReset;
            }
            Console.WriteLine("Explicit POR clears SRAM and restores the power-on clock and status domains");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRCUTimedPinConfiguration(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var bus = machine.SystemBus;
            const uint filteredPin = 0x27701;
            const uint pinInputEnable = 1u << 17, observations = 0x20000500;
            var writes = new List<(long Offset, uint Value)>();

            LoadResetHandler(machine, $@"
movw r0, #0xf000
movt r0, #0x4007
movs r1, #1
movw r2, #0x7701
movt r2, #2
movw r3, #{observations & 0xffff}
movt r3, #{observations >> 16}
.rept 227
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r3]
.rept 30
nop
.endr
b .");
            cpu.PerformanceInMips = 1;
            bus.WriteDoubleWord(RcuBase + 4, filteredPin & ~pinInputEnable);
            rcu.SetResetPin(false);
            bus.SetHookBeforePeripheralWrite<uint>(rcu, RecordWrite);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;

                // RPFR is written after 234 instructions. FLTVAL=119 uses a 10 µs SIRC window.
                RunFor(242_000);
                Expect(writes.Count == 2, $"RSSR and RPFR each dispatch once, got {string.Join(", ", writes)}");
                Expect(writes[0] == (0L, 1u) && writes[1] == (4L, filteredPin), "the guest acknowledges RSSR before arming RPFR");
                Equal((uint)RcuBase + 8, bus.ReadDoubleWord(observations), "the guest completes address writeback before reset");
                Equal(filteredPin, bus.ReadDoubleWord(RcuBase + 4), "the guest has enabled the RESET_b input filter");
                Expect(cpu.Clocked, "the RESET_b filter has not expired 242 µs after guest start");
            }
            finally
            {
                bus.SetHookBeforePeripheralWrite<uint>(rcu, null);
            }
            RunFor(5_000);
            Expect(!cpu.Clocked, "the RESET_b filter expires by 247 µs after guest start");
            Equal(0, bus.ReadDoubleWord(RcuBase), "a qualified low holds the CPU before reset-pin release");
            rcu.SetResetPin(true);
            RunFor(15_000);
            Equal(2, bus.ReadDoubleWord(RcuBase), "the qualified release reports RSSR.PIN");
            Console.WriteLine("RCU pin filter timing follows the guest RPFR write");
            Environment.ExitCode = 0;

            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }
        }

        public static void CheckYuntuRCUStandbyPin(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            const uint pcuStickyStatus = 0x4007e000, goNoGo11 = 1u << 23, goNoGo25 = 1u << 15;

            LoadResetHandler(machine);
            bus.WriteDoubleWord(RcuBase, 1);
            bus.WriteDoubleWord(0x4007c014, 4); // SIRC_STB_EN supplies the reset filter.
            bus.WriteDoubleWord(0x4007e00c, 3); // RPMEN and STANDBYEN select Standby.
            bus.WriteDoubleWord(RcuBase + 4, 0x27703); // 120 SIRC cycles with FLTSTEN.
            pcu.OnGPIO(4, true);
            pcu.OnGPIO(4, false);
            Equal(goNoGo11, bus.ReadDoubleWord(pcuStickyStatus) & (goNoGo11 | goNoGo25),
                "programming RPMEN does not suppress Go/NoGo while the MCU remains active");

            var resets = 0;
            void OnReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            // Complete the initial WFI time grant before observing the sleep state.
            machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
            machine.MachineReset += OnReset;
            try
            {
                cpu.IsHalted = false;
                RunFor(80_000);
                Expect(nvic.InDeepSleep.IsSet && scu.FastBusFrequency == 0 && scu.SourceFrequency(2) == 12_000_000,
                    "firmware enters Standby with SIRC retained");
                pcu.OnGPIO(5, true);
                pcu.OnGPIO(5, false);
                Equal(goNoGo11, bus.ReadDoubleWord(pcuStickyStatus) & (goNoGo11 | goNoGo25),
                    "Standby preserves previous Go/NoGo status without registering a new detector event");
                rcu.SetResetPin(false);
                RunFor(4000);
                rcu.SetResetPin(true);
                RunFor(20_000);
                Expect(nvic.InDeepSleep.IsSet && cpu.Clocked && resets == 0, "FLTSTEN rejects a 4 us low pulse in Standby");

                rcu.SetResetPin(false);
                RunFor(20_000);
                Expect(!cpu.Clocked && resets == 0, "qualified low level holds a Standby CPU in reset");
                rcu.SetResetPin(true);
                RunFor(4000);
                rcu.SetResetPin(false);
                RunFor(20_000);
                Expect(!cpu.Clocked && resets == 0, "FLTSTEN rejects a 4 us release in Standby");
                rcu.SetResetPin(true);
                RunFor(20_000);
            }
            finally
            {
                machine.MachineReset -= OnReset;
            }

            Equal(1, (uint)resets, "qualified release causes one reset");
            Equal(2, bus.ReadDoubleWord(RcuBase), "filtered Standby reset attributes RSSR.PIN");
            Equal(0x2ff00, bus.ReadDoubleWord(RcuBase + 4), "filtered Standby reset restores RPFR");
            Expect(cpu.Clocked && !nvic.InDeepSleep.IsSet, "qualified release restores the CPU clock and active mode");
            Console.WriteLine("RCU rejects short RESET_b pulses in Standby");
            Environment.ExitCode = 0;
        }

        private static (uint Vector, uint Scheduler, uint Startup, uint StartupReturn, uint WFI) StartupHooks(bool bankB)
            => bankB ? (0x7220u, 0x51220u, 0x1a6ecu, 0x1a714u, 0x49834u)
                : (0x7970u, 0x52484u, 0x1afbcu, 0x1afe4u, 0x4aa98u);

        public static void CheckYuntuRCUFirmwareEarlyWatchdog(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var bus = machine.SystemBus;
            var (vector, scheduler, startup, startupReturn, _) = StartupHooks(bankB);
            const uint watchdog = 1u << 18, powerOn = 1;
            var marker = Enumerable.Repeat((byte)0xa5, StartupRetentionBytes).ToArray();
            var boots = 0;
            uint? afterStatus = null, acknowledgement = null;
            var retainedBeforeStartup = false;
            var clearedByStartup = false;
            uint warmStatus = 0;
            var retainedOnReset = false;
            // Deliver WDG0 before the original startup has a chance to acknowledge POR_LVD.
            cpu.Clocked = false;
            bus.WriteBytes(marker, StartupRetention);
            machine.MachineReset += _ => cpu.Clocked = true;
            machine.ScheduleAction(TimeInterval.FromMicroseconds(1u), _ => rcu.OnGPIO(1, true));
            cpu.AddHook(vector, (_, _) =>
            {
                boots++;
                warmStatus = bus.ReadDoubleWord(RcuBase);
                retainedOnReset = !rcu.WasPowerOnReset && bus.ReadBytes(StartupRetention, StartupRetentionBytes).SequenceEqual(marker);
            });
            cpu.AddHook(startup, (_, _) =>
                retainedBeforeStartup = bus.ReadBytes(StartupRetention, StartupRetentionBytes).SequenceEqual(marker));
            cpu.AddHook(startupReturn, (_, _) =>
            {
                clearedByStartup = bus.ReadBytes(StartupRetention, StartupRetentionBytes).All(value => value == 0);
                afterStatus = bus.ReadDoubleWord(RcuBase);
            });
            cpu.AddHook(scheduler, (_, _) => result.Verify(() =>
            {
                Equal(1, (uint)boots, "early watchdog boot count");
                Equal(powerOn | watchdog, warmStatus, "watchdog before the first POR_LVD acknowledgement");
                Expect(retainedOnReset, "the watchdog reset keeps SRAM intact despite the pending POR_LVD flag");
                Expect(retainedBeforeStartup && clearedByStartup, "the original startup clears SRAM on the pending POR_LVD flag");
                Expect(acknowledgement == (powerOn | watchdog) && afterStatus == 0,
                    $"startup writes the pending causes back to RSSR, wrote 0x{acknowledgement:x}, read 0x{afterStatus:x}");
            }, $"Original bank {(bankB ? 'B' : 'A')} processed POR_LVD after an early watchdog reset"));
            bus.SetHookBeforePeripheralWrite<uint>(rcu, (value, offset) =>
            {
                if(offset == 0 && retainedBeforeStartup && !afterStatus.HasValue) acknowledgement ??= value;
                return value;
            });
            try
            {
                result.Run();
            }
            finally
            {
                bus.SetHookBeforePeripheralWrite<uint>(rcu, null);
            }
        }

        public static void CheckYuntuRCUFirmwareRestart(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioE = (YuntuGPIO)machine["sysbus.gpioe"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var bus = machine.SystemBus;
            const uint retentionCanaryAddress = StartupRetention + (uint)(StartupRetentionBytes - sizeof(uint));
            const uint retentionCanary = 0x5265746e;
            var bank = bankB ? 'B' : 'A';
            var (resetVector, scheduler, startup, startupReturn, wfi) = StartupHooks(bankB);
            var coldRetention = Enumerable.Repeat((byte)0xa5, StartupRetentionBytes).ToArray();
            byte[] pinResetRetention = null;
            uint savedRetentionWord = 0;
            uint statusBeforeStartup = 0;
            var reachedStartupWithExpectedRetention = false;
            var clearedColdRetention = false;
            var preservedPinResetRetention = false;
            var resetEntries = new List<(uint Status, uint Marker)>();
            var schedulerEntries = 0;
            var wfiEntries = 0;
            var powerDownEntries = 0;
            uint? resetMux = null;
            pcu.PowerDown.AddStateChangedHook(active =>
            {
                if(active && ++powerDownEntries > 1)
                {
                    result.Fail("Unexpected second PowerDown after the PA5 wake");
                }
            });
            gpioA.OnGPIO(ResetPad, true);
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => gpioE.OnGPIO(9, true));

            cpu.AddHook(resetVector, (_, _) =>
            {
                var resetStatus = bus.ReadDoubleWord(RcuBase);
                var retainedMarker = bus.ReadDoubleWord(RegisterFileBase + 7 * sizeof(uint));
                resetEntries.Add((resetStatus, retainedMarker));
                if(resetEntries.Count == 1)
                {
                    bus.WriteBytes(coldRetention, StartupRetention);
                }
            });
            // Verify the original startup routine that clears only this region on RSSR.POR_LVD.
            cpu.AddHook(startup, (_, _) =>
            {
                statusBeforeStartup = bus.ReadDoubleWord(RcuBase);
                var expected = resetEntries.Count == 1 ? coldRetention : pinResetRetention;
                reachedStartupWithExpectedRetention = expected != null &&
                    bus.ReadBytes(StartupRetention, StartupRetentionBytes).SequenceEqual(expected);
            });
            cpu.AddHook(startupReturn, (_, _) =>
            {
                var statusAfterStartup = bus.ReadDoubleWord(RcuBase);
                var retained = bus.ReadBytes(StartupRetention, StartupRetentionBytes);
                if(resetEntries.Count == 1)
                {
                    clearedColdRetention = reachedStartupWithExpectedRetention && statusBeforeStartup == 1 &&
                        statusAfterStartup == 0 && retained.All(value => value == 0);
                }
                else if(resetEntries.Count == 2 && pinResetRetention != null)
                {
                    preservedPinResetRetention = reachedStartupWithExpectedRetention && statusBeforeStartup == 2 &&
                        statusAfterStartup == 2 && retained.SequenceEqual(pinResetRetention);
                    bus.WriteDoubleWord(retentionCanaryAddress, savedRetentionWord);
                }
            });
            cpu.AddHook(scheduler, (_, _) =>
            {
                if(++schedulerEntries < 2)
                {
                    return;
                }
                result.Verify(() =>
                {
                    Equal(2, (uint)schedulerEntries, "FreeRTOS start count");
                    Equal(1, (uint)wfiEntries, $"bank {bank} requested PowerDown once");
                    Equal(1, (uint)powerDownEntries, "PowerDown entry count");
                    Expect(!pcu.IsPowerDown, "PA5 woke the MCU before the scheduler restarted");
                    Expect(resetMux == ResetPadFunction, $"PA5 selected RESET_b at the pulse, PCR5 mux=0x{resetMux:x}");
                    Equal(2, (uint)resetEntries.Count, "reset vector entry count");
                    Equal(1, resetEntries[0].Status, "cold boot reports RSSR.POR_LVD");
                    Equal(0, resetEntries[0].Marker, "cold boot clears REGFILE.DR7");
                    Equal(2, resetEntries[1].Status, "PA5 restart reports RSSR.PIN");
                    Equal(0xa5a5a5a5, resetEntries[1].Marker, "PA5 restart retains REGFILE.DR7");
                    Expect(clearedColdRetention, "original cold startup clears its retained SRAM block and RSSR.POR_LVD");
                    Expect(preservedPinResetRetention, "original PA5 restart preserves its retained SRAM block and RSSR.PIN");
                }, $"Original bank {bank} returned to FreeRTOS after PA5 reset in PowerDown");
            });
            cpu.AddHook(wfi, (_, _) =>
            {
                wfiEntries++;
                cpu.SyncTime();
                gpioE.OnGPIO(9, false);
                machine.ScheduleAction(TimeInterval.FromMilliseconds(20u), _ =>
                {
                    resetMux = bus.ReadDoubleWord(ResetPadMux) & (7u << 8);
                    if(!pcu.IsPowerDown || resetMux != ResetPadFunction)
                    {
                        result.Fail($"PA5 pulse requires PowerDown and ALT7, " +
                            $"PowerDown={pcu.IsPowerDown}, PCR5 mux=0x{resetMux:x}");
                        return;
                    }
                    savedRetentionWord = bus.ReadDoubleWord(retentionCanaryAddress);
                    bus.WriteDoubleWord(retentionCanaryAddress, retentionCanary);
                    pinResetRetention = bus.ReadBytes(StartupRetention, StartupRetentionBytes);
                    gpioA.OnGPIO(ResetPad, false);
                });
                machine.ScheduleAction(TimeInterval.FromMilliseconds(30u), _ => gpioA.OnGPIO(ResetPad, true));
            });
            result.Run();
        }

        public static void CheckYuntuRCUFirmwareWatchdogDiagnostic(this IMachine machine)
        {
            var result = new YuntuFirmwareCheck(machine);
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            WatchOriginalResetDiagnostic(machine, result, (0x7220, 0x51220, 0x2cf4c, 0x2d14a),
                1u << 18, 0, "Original bank B cleared and omitted the watchdog reset cause",
                onFirstScheduler: () =>
                {
                    // Deliver the WDG0 reset request at its RCU input to isolate reset handling.
                    machine.ScheduleAction(TimeInterval.FromMilliseconds(1u), _ => rcu.OnGPIO(1, true));
                });
            result.Run();
        }

        public static void CheckYuntuRCUFirmwareWatchdogInterrupt(this IMachine machine)
        {
            var result = new YuntuFirmwareCheck(machine);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var watchdog = (YuntuWatchdog)machine["sysbus.wdg0"];
            var bus = machine.SystemBus;
            const int control = 0x4, timeout = 0xc, count = 0x14, interruptFlag = 0x18;
            const uint useSxosc = 1u << 3, interruptBeforeReset = 1u << 4, enable = 1;
            const uint watchdogInterrupt = 1u << 22, nvicEnable = 0xe000e100;
            const uint savedPowerReason = 0x1ffffd10, expectedPowerReason = 2;
            const uint watchdogHelperReturn = 0x385b1;
            const uint aircr = 0xe000ed0c, systemResetRequestMask = 0xffff0004, systemResetRequest = 0x05fa0004;
            var handlerEntries = 0;
            var interruptBeforeAnyReset = false;
            ulong? watchdogHelperLink = null;
            byte? reasonAfterSave = null;
            var calledResetFromWatchdog = false;
            (ulong Pc, ulong Address, ulong Value, byte Reason)? resetWrite = null;
            var expire = typeof(YuntuWatchdog).GetMethod("Expire", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new RecoverableException("WDG0 counter expiry callback is unavailable");

            cpu.AddHook(0x385a8, (_, _) =>
            {
                handlerEntries++;
                interruptBeforeAnyReset = watchdog.ReadDoubleWord(interruptFlag) == 1 &&
                    !watchdog.ResetRequest.IsSet && bus.ReadDoubleWord(RcuBase) == 0;
            });
            // BL from the original ISR places 0x385b1 in LR. The helper tests bit 2 of that live LR
            // and takes the MSP branch, which saves reason 2 at the call immediately before 0x2dbd2.
            cpu.AddHook(0x2db0c, (_, _) => watchdogHelperLink = cpu.GetRegister(14).RawValue);
            cpu.AddHook(0x2dbd2, (_, _) =>
            {
                reasonAfterSave = bus.ReadByte(savedPowerReason);
            });
            cpu.AddHook(0x2dbd6, (_, _) => calledResetFromWatchdog = true);
            bus.AddWatchpointHook(aircr, SysbusAccessWidth.DoubleWord, Access.Write, (_, address, _, value) =>
            {
                if(handlerEntries == 1 && !resetWrite.HasValue)
                {
                    resetWrite = ((ulong)cpu.PC, address, value, bus.ReadByte(savedPowerReason));
                    var write = resetWrite.Value;
                    Console.WriteLine($"Watchdog AIRCR write at PC=0x{write.Pc:x}, address=0x{write.Address:x}, " +
                        $"value=0x{write.Value:x}, helper LR=0x{watchdogHelperLink:x}, " +
                        $"retained reason=0x{write.Reason:x}, reason after save=0x{reasonAfterSave:x}");
                }
            });

            WatchOriginalResetDiagnostic(machine, result, (0x7970, 0x52484, 0x2dbe8, 0x2dde6),
                1u << 8, 0x20, "Original bank A handled the first watchdog timeout and requested software reset",
                onFirstScheduler: () => machine.ScheduleAction(TimeInterval.FromMilliseconds(50u), _ =>
                {
                    var configuredControl = watchdog.ReadDoubleWord(control);
                    var configuredTimeout = watchdog.ReadDoubleWord(timeout);
                    if((configuredControl & (enable | useSxosc | interruptBeforeReset)) != (enable | interruptBeforeReset) ||
                        configuredTimeout != 48_000_000 || watchdog.ReadDoubleWord(count) == 0 ||
                        (bus.ReadDoubleWord(nvicEnable) & watchdogInterrupt) == 0)
                    {
                        result.Fail($"WDG0 is not armed for IRQ22, " +
                            $"CR=0x{configuredControl:x}, TOVR={configuredTimeout}");
                        return;
                    }
                    // Deliver the existing device's countdown event without waiting four virtual seconds.
                    machine.ClockSource.ExecuteInLock(() =>
                    {
                        expire.Invoke(watchdog, null);
                    });
                }),
                verifyScenario: () =>
                {
                    Equal(1, (uint)handlerEntries, "the first timeout executes the original watchdog handler once");
                    Expect(interruptBeforeAnyReset, "the handler sees WDG0.IFR before any watchdog reset request");
                    Expect(watchdogHelperLink == watchdogHelperReturn,
                        $"the original watchdog helper sees the ISR's BL return address, observed LR=0x{watchdogHelperLink:x}");
                    Expect(reasonAfterSave == expectedPowerReason,
                        $"the original helper's MSP branch saves reason 2, observed {reasonAfterSave}");
                    Expect(calledResetFromWatchdog, "the original watchdog path calls the software reset routine");
                    Expect(resetWrite.HasValue, "the original handler issues an AIRCR write after IRQ22");
                    var write = resetWrite.Value;
                    Equal(systemResetRequest, (uint)write.Value & systemResetRequestMask,
                        $"the AIRCR write at PC=0x{write.Pc:x}, address=0x{write.Address:x} requests SYSRESETREQ");
                    Equal(expectedPowerReason, write.Reason, "the saved reason remains present at the AIRCR write");
                });
            result.Run();
        }

        public static void CheckYuntuRCUFirmwareBootState(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var bus = machine.SystemBus;
            var scheduler = YuntuBootProbe.Scheduler(bankB);
            const uint bootStateWord = 0x0013f800, bootStateMirror = 0x1fff0400;
            const uint retainedRegister = RegisterFileBase + 4 * sizeof(uint);
            const uint retainedState = 0x315face7, programmedState = 0x728bac49;
            const uint efmStatus = 0x40010004, efmCommand = 0x40010008, efmUnlock = 0x40010200;
            const uint efmIdleAndDone = 0x81, efmClearFlags = 0x4f;
            const uint softwareReset = 0x05fa0004, aircr = 0xe000ed0c;
            var resetVector = bus.ReadDoubleWord(4) & ~1u;
            var resetCauses = new List<uint>();
            (uint ReturnValue, uint Mirror)? firstRead = null;
            (uint ReturnValue, uint Mirror, uint Retained)? warmRead = null;
            var schedulerEntries = 0;

            Equal(uint.MaxValue, bus.ReadDoubleWord(bootStateWord), "the original DFlash boot state is erased");
            bus.WriteDoubleWord(retainedRegister, retainedState);
            cpu.AddHook(resetVector, (_, _) => resetCauses.Add(bus.ReadDoubleWord(RcuBase)));
            // The original bank A and B readers return the value also stored in the SRAM mirror.
            cpu.AddHook(bankB ? 0x8322u : 0x8b12u, (_, _) =>
            {
                var read = (ReturnValue: (uint)cpu.GetRegister(0).RawValue, Mirror: bus.ReadDoubleWord(bootStateMirror));
                if(resetCauses.Count == 1)
                {
                    firstRead ??= read;
                    return;
                }
                warmRead ??= (read.ReturnValue, read.Mirror, bus.ReadDoubleWord(retainedRegister));
            });
            cpu.AddHook(scheduler, (_, _) =>
            {
                if(++schedulerEntries == 1)
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(1u), _ => ProgramBootState());
                    return;
                }
                result.Verify(() =>
                {
                    Equal(2, (uint)schedulerEntries, "FreeRTOS start count");
                    Equal(2, (uint)resetCauses.Count, "boot count");
                    Equal(1, resetCauses[0], "first boot cause");
                    Equal(1u << 8, resetCauses[1], "warm boot cause");
                    Expect(firstRead.HasValue && warmRead.HasValue, "the original reader ran on both boots");
                    Equal(retainedState, firstRead.Value.ReturnValue, "erased DFlash reads from REGFILE.DR4");
                    Equal(retainedState, firstRead.Value.Mirror, "the fallback value reaches the SRAM mirror");
                    Equal(retainedState, warmRead.Value.Retained, "warm reset retains REGFILE.DR4");
                    Equal(programmedState, warmRead.Value.ReturnValue, "programmed DFlash takes precedence over REGFILE.DR4");
                    Equal(programmedState, warmRead.Value.Mirror, "the programmed value reaches the SRAM mirror");
                }, "Original firmware selected the retained register and then the programmed DFlash boot state");
            });
            result.Run();

            void ProgramBootState()
            {
                bus.WriteDoubleWord(efmStatus, efmClearFlags);
                bus.WriteDoubleWord(bootStateWord, programmedState);
                bus.WriteDoubleWord(bootStateWord + 4, uint.MaxValue);
                bus.WriteDoubleWord(efmUnlock, 0xfd9573f5);
                bus.WriteDoubleWord(efmCommand, 0x03);
                machine.ScheduleAction(TimeInterval.FromMicroseconds(100u), _ =>
                {
                    var status = bus.ReadDoubleWord(efmStatus);
                    if((status & 0xff) != efmIdleAndDone || bus.ReadDoubleWord(bootStateWord) != programmedState)
                    {
                        result.Fail($"EFM did not program the virtual DFlash boot word, status 0x{status:x}");
                        return;
                    }
                    bus.WriteDoubleWord(aircr, softwareReset);
                });
            }
        }

        public static void CheckYuntuRCUFirmwareLowPowerAcknowledge(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var gpioe = (YuntuGPIO)machine["sysbus.gpioe"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            const uint lowPowerAcknowledgeReset = 1u << 19;
            const byte lowPowerAcknowledgeDiagnostic = 0x02;
            var withholdAcknowledge = false;
            var acknowledgeWithheld = false;
            var enteredPowerDown = false;
            var wfiEntries = 0;

            bool Acknowledge()
            {
                acknowledgeWithheld |= withholdAcknowledge;
                return !withholdAcknowledge;
            }
            RegisterTestLowPowerParticipant(pcu, Acknowledge);
            pcu.PowerDown.AddStateChangedHook(active => enteredPowerDown |= active);
            machine.MachineReset += _ => withholdAcknowledge = false;
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => gpioe.OnGPIO(9, true));

            cpu.AddHook(bankB ? 0x49834u : 0x4aa98u, (_, _) =>
            {
                if(++wfiEntries != 1)
                {
                    return;
                }
                cpu.SyncTime();
                pcu.LowPowerAcknowledgeTimeoutMicroseconds = 100; // Test deadline for the missing acknowledgement.
                withholdAcknowledge = true;
                gpioe.OnGPIO(9, false);
            });

            void CheckAcknowledgeTimeout()
            {
                Equal(1, (uint)wfiEntries, "the original firmware requested PowerDown once");
                Expect(acknowledgeWithheld, "the PCU consulted the participant with a withheld acknowledgement");
                Expect(!enteredPowerDown, "the missing acknowledgement prevented effective PowerDown");
            }

            var bus = machine.SystemBus;
            var diagnosticHooks = bankB
                ? (0x7220u, 0x51220u, 0x2cf4cu, 0x1b03cu)
                : (0x7970u, 0x52484u, 0x2dbe8u, 0x1b90cu);
            var (beforeSetters, setPowerReason, setResetFlags, writeRecord) = bankB
                ? (0x2d14au, 0x2d168u, 0x2d184u, 0x1b88cu)
                : (0x2dde6u, 0x2de04u, 0x2de20u, 0x1c15cu);
            var resetFlagsMirror = bankB ? 0x1fff429cu : 0x1fff42a8u;
            var powerReasonMirror = resetFlagsMirror + 1;
            var nvmStaging = bankB ? 0x1fff439cu : 0x1fff43a8u;
            const uint dflashStart = 0x00100000;
            var nvmWrites = new List<(uint Selector, uint Value)>();
            byte[] beforeWrite = null;
            byte[] verifiedReadback = null;
            void ObserveNvMWrite(ICpuSupportingGdb _, ulong __)
            {
                if(wfiEntries == 1)
                {
                    nvmWrites.Add(((uint)cpu.GetRegister(0).RawValue, (uint)cpu.GetRegister(1).RawValue));
                }
            }
            cpu.AddHook(beforeSetters, (_, _) =>
            {
                if(wfiEntries == 1 && bus.ReadByte(resetFlagsMirror) == lowPowerAcknowledgeDiagnostic)
                {
                    // Exercise the original setter even when the supplied dump already contains this diagnostic.
                    bus.WriteByte(resetFlagsMirror, 0);
                }
            });
            cpu.AddHook(setPowerReason, ObserveNvMWrite);
            cpu.AddHook(setResetFlags, ObserveNvMWrite);
            cpu.AddHook(writeRecord, (_, _) =>
            {
                if(beforeWrite == null && nvmWrites.Count == 2 && cpu.GetRegister(0).RawValue == IPKDFlashJournal.ResetRecord &&
                    bus.ReadByte(resetFlagsMirror) == lowPowerAcknowledgeDiagnostic)
                {
                    beforeWrite = bus.ReadBytes(dflashStart, IPKDFlashJournal.Size);
                }
            });

            // The original reader passes the record ID and CRC verdict in R0 and R1.
            bool CaptureVerifiedReadback()
            {
                if(beforeWrite == null || cpu.GetRegister(0).RawValue != IPKDFlashJournal.ResetRecord || cpu.GetRegister(1).RawValue != 1)
                {
                    return false;
                }
                verifiedReadback = bus.ReadBytes(nvmStaging, IPKDFlashJournal.ResetRecordSize);
                return true;
            }
            WatchOriginalResetDiagnostic(machine, result, diagnosticHooks,
                lowPowerAcknowledgeReset, lowPowerAcknowledgeDiagnostic,
                $"Original bank {(bankB ? 'B' : 'A')} wrote and verified its LPACK diagnostic through DFlash",
                verifyScenario: () =>
                {
                    CheckAcknowledgeTimeout();
                    Equal(2, (uint)nvmWrites.Count, "the reset diagnostic calls both NvM setters");
                    Equal(0xca, nvmWrites[0].Selector, "the first NvM selector records the saved power reason");
                    Equal(1, nvmWrites[0].Value, "the saved power reason is the original Sleep entry code");
                    Equal(0xc9, nvmWrites[1].Selector, "the second NvM selector records decoded reset flags");
                    Equal(lowPowerAcknowledgeDiagnostic, nvmWrites[1].Value, "the decoded LPACK bit is passed to the NvM setter");
                    Equal(1, bus.ReadByte(powerReasonMirror), "the power reason reaches the NvM RAM mirror");
                    Equal(lowPowerAcknowledgeDiagnostic, bus.ReadByte(resetFlagsMirror), "the decoded LPACK bit reaches the NvM RAM mirror");
                    Equal(lowPowerAcknowledgeDiagnostic, verifiedReadback[60], "DFlash record 0x15 readback has the LPACK diagnostic");
                    Equal(1, verifiedReadback[61], "DFlash record 0x15 readback has the saved power reason");
                    var afterWrite = bus.ReadBytes(dflashStart, IPKDFlashJournal.Size);
                    Expect(IPKDFlashJournal.ContainsNewResetRecord(beforeWrite, afterWrite, verifiedReadback),
                        "the LPACK readback matches a newly written active DFlash record 0x15 with a valid CRC");
                },
                canSampleDiagnostic: CaptureVerifiedReadback);
            result.Run();
        }

        public static void CheckYuntuRCUFirmwareInterruptedPowerDown(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var (wfi, resume, resetDispatch) = bankB
                ? (0x49834u, 0x49836u, 0x1cb74u)
                : (0x4aa98u, 0x4aa9au, 0x1d450u);
            var diagnosticHooks = bankB
                ? (0x7220u, 0x51220u, 0x2cf4cu, 0x2d14au)
                : (0x7970u, 0x52484u, 0x2dbe8u, 0x2dde6u);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var gpioe = (YuntuGPIO)machine["sysbus.gpioe"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var bus = machine.SystemBus;
            const int wakeInterrupt = 17;
            const uint wakeInterruptBit = 1u << wakeInterrupt;
            const uint nvicEnable = 0xe000e100, nvicDisable = 0xe000e180, nvicClearPending = 0xe000e280;
            const uint resetPinWakeControl = 0x40062024, resetPinWakeEnable = 1;
            var wfiEntries = 0;
            var wakeInjected = false;
            var resumedOriginalCode = false;
            var removedWakeConfiguration = false;
            var enteredPowerDown = false;
            uint savedPrimask = 0;

            RegisterTestLowPowerParticipant(pcu, () => wfiEntries == 0);
            pcu.PowerDown.AddStateChangedHook(active => enteredPowerDown |= active);
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => gpioe.OnGPIO(9, true));

            cpu.AddHook(wfi, (_, _) =>
            {
                if(++wfiEntries != 1)
                {
                    return;
                }
                cpu.SyncTime();
                if((bus.ReadDoubleWord(resetPinWakeControl) & resetPinWakeEnable) == 0)
                {
                    result.Fail("the firmware did not arm RESET_b wake before WFI");
                    return;
                }
                // Let the IRQ wake WFI while PRIMASK prevents branching into a guest handler.
                savedPrimask = (uint)cpu.PRIMASK;
                cpu.PRIMASK = 1u;
                bus.WriteDoubleWord(nvicEnable, wakeInterruptBit);
                gpioe.OnGPIO(9, false);
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ =>
                {
                    if(!nvic.InDeepSleep.IsSet || pcu.IsPowerDown)
                    {
                        result.Fail("WFI did not wait for the peripheral acknowledgement");
                        return;
                    }
                    wakeInjected = true;
                    nvic.OnGPIO(wakeInterrupt, true);
                    nvic.OnGPIO(wakeInterrupt, false);
                });
            });
            cpu.AddHook(resume, (_, _) =>
            {
                resumedOriginalCode = wakeInjected && !nvic.IRQ.IsSet;
                bus.WriteDoubleWord(nvicDisable, wakeInterruptBit);
                bus.WriteDoubleWord(nvicClearPending, wakeInterruptBit);
                cpu.PRIMASK = savedPrimask;
            });
            // The original caller clears WURPE between the return from the power manager and this reset call.
            cpu.AddHook(resetDispatch, (_, _) =>
                removedWakeConfiguration = resumedOriginalCode && (bus.ReadDoubleWord(resetPinWakeControl) & resetPinWakeEnable) == 0);

            WatchOriginalResetDiagnostic(machine, result, diagnosticHooks,
                1u << 8, 0x20, $"Original bank {(bankB ? 'B' : 'A')} returned from an interrupted WFI and requested software reset",
                verifyScenario: () =>
                {
                    Equal(1, (uint)wfiEntries, "the test exercised one original PowerDown WFI");
                    Expect(resumedOriginalCode, "the IRQ returned to the original instruction after WFI");
                    Expect(removedWakeConfiguration, "the returned PowerDown call clears WURPE before software reset");
                    Expect(!enteredPowerDown, "the pending low-power acknowledgement prevented effective PowerDown");
                });
            result.Run();
        }

        private static void RegisterTestLowPowerParticipant(YuntuPowerController pcu, Func<bool> acknowledge)
        {
            var registerParticipant = typeof(YuntuPowerController).GetMethod("RegisterLowPowerParticipant",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new RecoverableException("PCU low-power participant registration is unavailable");
            registerParticipant.Invoke(pcu, new object[] { acknowledge });
        }

        private static void WatchOriginalResetDiagnostic(IMachine machine, YuntuFirmwareCheck result,
            (uint ResetVector, uint Scheduler, uint DecodeEntry, uint DiagnosticSample) hooks,
            uint expectedCause, byte expectedCode, string success, Action onFirstScheduler = null, Action verifyScenario = null,
            Func<bool> canSampleDiagnostic = null)
        {
            var cpu = (CortexM)machine["sysbus.cpu"];
            var bus = machine.SystemBus;
            const uint diagnosticByte = 0x1ffffd20;
            const uint interruptFlag = 0x18, nvicPending = 0xe000e200, watchdogIRQ = 1u << 22;
            var watchdog = (YuntuWatchdog)machine["sysbus.wdg0"];
            var externalWatchdog = (YuntuExternalWatchdog)machine["sysbus.ewdg0"];
            var resetEntries = new List<uint>();
            var schedulerEntries = 0;
            uint? diagnosticCause = null;
            (uint Status, byte Code)? diagnostic = null;

            // Both watchdogs share IRQ22. A pulse during startup could be cleared before the scheduler runs.
            machine.MachineReset += _ =>
            {
                watchdog.IRQ.AddStateChangedHook(WatchStartupIRQ);
                externalWatchdog.IRQ.AddStateChangedHook(WatchStartupIRQ);
            };

            void WatchStartupIRQ(bool active)
            {
                if(active && schedulerEntries < 2)
                {
                    result.Fail("A watchdog asserted IRQ22 during the second startup");
                }
            }

            void CheckCompleted()
            {
                if(schedulerEntries < 2 || !diagnostic.HasValue)
                {
                    return;
                }
                result.Verify(() =>
                {
                    Equal(2, (uint)schedulerEntries, "FreeRTOS start count");
                    Equal(2, (uint)resetEntries.Count, "reset vector entry count");
                    Equal(1, resetEntries[0], "cold boot reports RSSR.POR_LVD");
                    Equal(expectedCause, resetEntries[1], "warm reboot reports the requested RSSR cause");
                    Equal(expectedCause, diagnosticCause.Value, "RSSR cause is still visible at entry to the original decoder");
                    Equal(0, diagnostic.Value.Status, "the original decoder clears RSSR");
                    Equal(expectedCode, diagnostic.Value.Code, "the original decoder records the expected diagnostic byte");
                    verifyScenario?.Invoke();
                }, success);
            }

            cpu.AddHook(hooks.ResetVector, (_, _) => resetEntries.Add(bus.ReadDoubleWord(RcuBase)));
            cpu.AddHook(hooks.Scheduler, (_, _) =>
            {
                if(++schedulerEntries == 1)
                {
                    onFirstScheduler?.Invoke();
                }
                else if(watchdog.IRQ.IsSet || externalWatchdog.IRQ.IsSet || watchdog.ReadDoubleWord(interruptFlag) != 0 ||
                    (bus.ReadDoubleWord(nvicPending) & watchdogIRQ) != 0)
                {
                    result.Fail("A watchdog flag or pending IRQ22 survived reset");
                }
                CheckCompleted();
            });
            cpu.AddHook(hooks.DecodeEntry, (_, _) =>
            {
                if(resetEntries.Count == 2 && !diagnosticCause.HasValue)
                {
                    diagnosticCause = bus.ReadDoubleWord(RcuBase);
                    bus.WriteByte(diagnosticByte, 0xa5);
                }
            });
            // Sample the original firmware after the decoder's RSSR W1C write and any scenario-specific work.
            cpu.AddHook(hooks.DiagnosticSample, (_, _) =>
            {
                if(diagnosticCause.HasValue && !diagnostic.HasValue && (canSampleDiagnostic?.Invoke() ?? true))
                {
                    diagnostic = (bus.ReadDoubleWord(RcuBase), bus.ReadByte(diagnosticByte));
                    CheckCompleted();
                }
            });
        }

        public static void CheckYuntuRCUPowerDownPinRetention(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            const uint lowerOuter = 0x1fffbffc, lowerRetained = 0x1fffc000;
            const uint upperRetained = 0x20003ffc, upperOuter = 0x20004000;
            const uint pattern = 0x8cd184b2;
            const uint pcuStickyStatus = 0x4007e000;
            const uint goNoGo11 = 1u << 23, goNoGo25 = 1u << 15, goNoGoFlags = goNoGo11 | goNoGo25;

            LoadResetHandler(machine);
            bus.WriteDoubleWord(RcuBase, 1);
            bus.WriteDoubleWord(0x4007c014, 1u << 3); // SIRC_PD_EN.
            bus.WriteDoubleWord(RcuBase + 4, 0x27701); // 120 SIRC cycles with FLTSTEN clear.
            pcu.OnGPIO(4, true);
            pcu.OnGPIO(4, false);
            foreach(var address in new[] { lowerOuter, lowerRetained, upperRetained, upperOuter })
            {
                bus.WriteDoubleWord(address, pattern);
            }

            var resets = 0;
            void OnReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            void EnterPowerDown()
            {
                bus.WriteDoubleWord(0x4007e00c, 1);
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                cpu.IsHalted = false;
                RunFor(80_000);
                Expect(pcu.IsPowerDown, "firmware reaches PowerDown before reset");
            }

            machine.MachineReset += OnReset;
            try
            {
                EnterPowerDown();
                pcu.OnGPIO(5, true);
                pcu.OnGPIO(5, false);
                Equal(goNoGo11, bus.ReadDoubleWord(pcuStickyStatus) & goNoGoFlags,
                    "PowerDown preserves existing Go/NoGo flags without latching new detector events");
                rcu.SetResetPin(false);
                RunFor(4_000);
                rcu.SetResetPin(true);
                RunFor(20_000);
                Expect(pcu.IsPowerDown && resets == 0, "FLTEN rejects a short pulse in PowerDown without FLTSTEN");

                rcu.SetResetPin(false);
                RunFor(20_000);
                Expect(pcu.IsPowerDown && resets == 0, "RESET_b holds the MCU in reset until release");
                rcu.SetResetPin(true);
                RunFor(4_000);
                rcu.SetResetPin(false);
                RunFor(20_000);
                Expect(pcu.IsPowerDown && resets == 0, "the PowerDown filter also rejects a short release");
                rcu.SetResetPin(true);
                RunFor(20_000);
                Equal(1, (uint)resets, "releasing RESET_b triggers one reset");
                Equal(2, bus.ReadDoubleWord(RcuBase), "reset reports RSSR.PIN");
                Expect(!pcu.IsPowerDown, "the pin reset returns the MCU to active mode");
                Equal(goNoGo11, bus.ReadDoubleWord(pcuStickyStatus) & goNoGoFlags, "the pin reset retains the Go/NoGo flag");
                pcu.OnGPIO(5, true);
                pcu.OnGPIO(5, false);
                Equal(goNoGoFlags, bus.ReadDoubleWord(pcuStickyStatus) & goNoGoFlags, "Go/NoGo events latch again in Active mode");
                Equal(0, bus.ReadDoubleWord(lowerOuter), "PowerDown discards the lower outer bank through a pin reset");
                Equal(0, bus.ReadDoubleWord(upperOuter), "PowerDown discards the upper outer bank through a pin reset");
                Equal(pattern, bus.ReadDoubleWord(lowerRetained), "the lower central bank is retained");
                Equal(pattern, bus.ReadDoubleWord(upperRetained), "the upper central bank is retained");

                SeedRegisterFile(bus);
                EnterPowerDown();
                Equal(pattern, bus.ReadDoubleWord(lowerRetained), "lower SRAM survives re-entry into PowerDown");
                Equal(pattern, bus.ReadDoubleWord(upperRetained), "upper SRAM survives re-entry into PowerDown");
                pcu.SetVDDMillivolts(2800);
                RunFor(20_000);
                Expect(pcu.IsPowerDown && resets == 1, "low VDD holds the MCU in PowerDown until supply recovery");
                pcu.SetVDDMillivolts(2820);
                RunFor(80_000);
                Equal(2, (uint)resets, "supply recovery triggers one additional reset");
                Equal(1, bus.ReadDoubleWord(RcuBase), "supply recovery reports RSSR.POR_LVD");
                Expect(!pcu.IsPowerDown && !rcu.WasPowerOnReset, "LVD returns the MCU to active mode");
                Equal(0, bus.ReadDoubleWord(lowerRetained), "LVD clears the lower retention bank");
                Equal(0, bus.ReadDoubleWord(upperRetained), "LVD clears the upper retention bank");
                CheckRegisterFile(bus);
            }
            finally
            {
                machine.MachineReset -= OnReset;
            }

            Console.WriteLine("PowerDown SRAM retention survives a RESET_b wake and is cleared on LVD recovery");
            Environment.ExitCode = 0;
        }

        private sealed class ResetFixture
        {
            public ResetFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                rcu = (YuntuResetController)machine["sysbus.rcu"];
                pcu = (YuntuPowerController)machine["sysbus.pcu"];
                scu = (YuntuSystemClock)machine["sysbus.scu"];
                cpu.IsHalted = true;
            }

            public void OnReset(IMachine _)
            {
                // Cortex-M reset clears the debugger halt. Hold it again for the register-only fixture.
                cpu.IsHalted = true;
                resets.Add(rcu.ReadDoubleWord(0));
            }

            public void CheckPinFilter()
            {
                WritePinFilter(0x27701);
                rcu.SetResetPin(false);
                RunFor(4000);
                rcu.SetResetPin(true);
                RunFor(20_000);
                CheckClockAndReason(true, 1, "short assertion is rejected");
                rcu.WriteDoubleWord(0, 1);

                rcu.SetResetPin(false);
                RunFor(9900);
                CheckClockAndReason(true, 0, "short assertion has yet to qualify");
                RunFor(1000);
                CheckClockAndReason(false, 0, "qualified assertion stops the core before resetting");
                rcu.SetResetPin(true);
                RunFor(4000);
                rcu.SetResetPin(false);
                RunFor(20_000);
                CheckClockAndReason(false, 0, "short release is rejected");
                rcu.SetResetPin(true);
                RunFor(9900);
                CheckClockAndReason(false, 0, "short release has yet to qualify");
                RunFor(10_000);
                CheckClockAndReason(true, 2, "only a qualified release resets and restores the core clock");
                rcu.WriteDoubleWord(0, 2);
                Equal(0x2ff00, rcu.ReadDoubleWord(4), "RSTPIN_CR reset value");

                WritePinFilter(0x7701);
                rcu.SetResetPin(false);
                RunFor(50_000);
                rcu.SetResetPin(true);
                RunFor(50_000);
                Expect(cpu.Clocked, "RSTPIN_IBE gates the physical input");
                Equal(0x7701, rcu.ReadDoubleWord(4), "disabled pin leaves RSTPIN_CR unchanged");

                WritePinFilter(0x27701);
                pcu.OnGPIO(0, true);
                rcu.SetResetPin(false);
                RunFor(1000);
                Expect(!cpu.Clocked, "FLTSTEN clear bypasses assertion filtering in deep sleep");
                rcu.SetResetPin(true);
                RunFor(2000);
                CheckClockAndReason(true, 2, "FLTSTEN clear bypasses release filtering in deep sleep");
                rcu.WriteDoubleWord(0, 2);

                WritePinFilter(0x27703);
                pcu.OnGPIO(0, true);
                rcu.SetResetPin(false);
                RunFor(4000);
                rcu.SetResetPin(true);
                RunFor(20_000);
                Expect(cpu.Clocked, "FLTSTEN retains assertion filtering in deep sleep");
                Equal(0x27703, rcu.ReadDoubleWord(4), "a filtered pulse leaves RSTPIN_CR unchanged");
                pcu.OnGPIO(0, false);

                WritePinFilter(0x27701);
                rcu.SetResetPin(false);
                RunFor(6_000);
                WritePinFilter(0x27703);
                Equal(0x27703, rcu.ReadDoubleWord(4), "FLTSTEN is writable in Active mode");
                RunFor(3_000);
                Expect(cpu.Clocked, "changing FLTSTEN does not bypass active filtering");
                RunFor(2_000);
                Expect(!cpu.Clocked, "changing FLTSTEN does not restart the active filter window");
                rcu.SetResetPin(true);
                RunFor(20_000);
                CheckClockAndReason(true, 2, "the active filter qualifies RESET_b release");
            }

            public void CheckReprogrammedPinFilter()
            {
                const uint enabled = (1u << 17) | 1;
                const uint originalCycles = 120, newCycles = 240;
                const ulong originalDuration = 10_000, newDuration = 20_000;
                var resetCount = resets.Count;
                // Register the write before the filtered pin can queue an expiry at the same tick.
                var reprogram = new LimitTimer(machine.ClockSource, 12_000_000, rcu, "RESET_b filter reprogram",
                    limit: originalCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                using var pin = new YuntuResetController(machine, cpu, scu);
                reprogram.LimitReached += () => pin.WriteDoubleWord(4, enabled | ((newCycles - 1) << 8));
                pin.WriteDoubleWord(4, enabled | ((originalCycles - 1) << 8));
                reprogram.Enabled = true;
                pin.SetResetPin(false);

                RunFor(originalDuration - 1);
                Expect(cpu.Clocked, "the reset pin is still qualifying before the original deadline");
                RunFor(1);
                Equal(enabled | ((newCycles - 1) << 8), pin.ReadDoubleWord(4), "RPFR changes at the original deadline");
                Expect(cpu.Clocked, "the queued expiry leaves the CPU clock running through the RPFR write");
                RunFor(newDuration - 1);
                Expect(cpu.Clocked, "the new filter width needs its final SIRC cycle");
                pin.SetResetPin(true);
                RunFor(newDuration);
                Expect(cpu.Clocked && resets.Count == resetCount, "the short level is discarded without resetting the CPU");
            }

            public void CheckOverlappingPinSources()
            {
                var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
                const uint filterFor120SircCycles = 0x27701;
                const uint pinReset = 1u << 1;
                var resetCount = resets.Count;
                rcu.WriteDoubleWord(0, pinReset);
                gpioa.OnGPIO(ResetPad, true);
                bus.WriteDoubleWord(ResetPadMux, ResetPadFunction);
                WritePinFilter(filterFor120SircCycles);

                rcu.SetResetPin(false);
                RunFor(4_000);
                gpioa.OnGPIO(ResetPad, false);
                RunFor(4_000);
                rcu.SetResetPin(true);
                RunFor(1_999);
                Expect(cpu.Clocked, "RESET_b still qualifies before the original deadline");
                RunFor(1);
                Expect(!cpu.Clocked && resets.Count == resetCount,
                    "handing off RESET_b to PA5 preserves the original qualification deadline");

                gpioa.OnGPIO(ResetPad, true);
                RunFor(9_900);
                Expect(!cpu.Clocked && resets.Count == resetCount, "the PA5 release still needs filtering");
                RunFor(1_000);
                CheckClockAndReason(true, pinReset, "the qualified PA5 release restarts the CPU");
                Expect(resets.Count == resetCount + 1, "the overlapping reset sources produce one pin reset");
                gpioa.ReleaseExternalInput(ResetPad);
            }

            public void CheckResetCauses()
            {
                BeginResetSequence();
                SeedRegisterFile(bus);
                rcu.OnGPIO(0, true);
                rcu.OnGPIO(1, true);
                rcu.OnGPIO(2, true);
                RunFor(100_000);
                CheckResetHistory(0x50100);
                CheckRegisterFile(bus);
                rcu.WriteDoubleWord(0, 0x10000);
                Equal(0x40100, rcu.ReadDoubleWord(0), "RSSR clears selected reset flags");
                rcu.WriteDoubleWord(0, 0x40100);

                rcu.OnGPIO(1, true);
                RunFor(100_000);
                CheckResetHistory(0x50100, 0x40000);
                CheckRegisterFile(bus);
                rcu.WriteDoubleWord(0, 0x40000);
                rcu.OnGPIO(0, true);
                rcu.SetResetPin(false);
                RunFor(100_000);
                CheckResetHistory(0x50100, 0x40000);
                Expect(!cpu.Clocked, "asserted RESET_b delays the reset and stops the core clock");
                rcu.SetResetPin(true);
                RunFor(100_000);
                CheckResetHistory(0x50100, 0x40000, 0x102);
                Expect(cpu.Clocked && !rcu.WasInternalReset, "software and pin release produce one external reset");
                CheckRegisterFile(bus);

                pcu.OnGPIO(6, true);
                RunFor(100_000);
                CheckResetHistory(0x50100, 0x40000, 0x102, 1);
                Expect(!rcu.WasPowerOnReset && rcu.WasInternalReset, "LVD discards prior SW and PIN causes without a cold POR");
                CheckRegisterFile(bus);
            }

            public void CheckCoincidentReset()
            {
                const uint software = 1u << 8, pin = 1u << 1, combined = software | pin;
                BeginResetSequence();
                var releases = 0u;
                void CountRelease() => releases++;
                rcu.ResetPinReleased += CountRelease;
                try
                {
                    // Queue both unfiltered edges before the pending software reset can run.
                    rcu.OnGPIO(0, true);
                    rcu.SetResetPin(false);
                    rcu.SetResetPin(true);
                    RunFor(20_000);
                    CheckResetHistory(combined);
                    CheckClockAndReason(true, combined, "the combined reset restores the CPU clock");
                    Expect(!rcu.WasInternalReset && !rcu.ResetPinPullLow.IsSet, "RESET_b is released after the external reset");

                    bus.WriteDoubleWord(RcuBase, software);
                    CheckClockAndReason(true, pin, "only the pin flag remains pending");
                    rcu.OnGPIO(0, true);
                    RunFor(20_000);
                    CheckResetHistory(combined, combined);
                    Expect(rcu.WasInternalReset, "a pending pin flag does not turn a later software reset into a pin reset");
                    Equal(1, releases, "a retained pin flag cannot signal a second physical release");

                    bus.WriteDoubleWord(RcuBase, combined);
                    RunFor(100_000);
                    CheckResetHistory(combined, combined);
                    CheckClockAndReason(true, 0, "acknowledged reset causes stay clear");
                    Equal(1, releases, "the pulse produces exactly one qualified release");
                }
                finally
                {
                    rcu.ResetPinReleased -= CountRelease;
                }
            }

            public void CheckCoincidentLowVoltageAndPinReset()
            {
                const uint powerOn = 1u << 31;
                const uint goNoGo11 = 1u << 23;
                BeginResetSequence();
                pcu.WriteDoubleWord(0, powerOn);
                pcu.OnGPIO(4, true);
                pcu.OnGPIO(4, false);
                var pinReleases = 0;
                void CountPinRelease() => pinReleases++;
                rcu.ResetPinReleased += CountPinRelease;
                try
                {
                    pcu.OnGPIO(6, true);
                    pcu.OnGPIO(6, false);
                    rcu.OnGPIO(0, true);
                    rcu.SetResetPin(false);
                    RunFor(100_000);
                    CheckResetHistory();
                    Equal(0, rcu.ReadDoubleWord(0), "RSSR stays clear until the qualified pin release");
                    Expect(!cpu.Clocked, "asserted RESET_b holds simultaneous LVD and software resets");

                    rcu.SetResetPin(true);
                    RunFor(100_000);
                    CheckResetHistory(0x103);
                    Equal(1, (uint)pinReleases, "combined reset publishes one physical pin release");
                    Expect(cpu.Clocked && !rcu.WasPowerOnReset && !rcu.WasInternalReset,
                        "combined reset resumes the CPU with the external reset classification");
                    Equal(goNoGo11, pcu.ReadDoubleWord(0), "LVD and pin reset preserve the Go/NoGo flag without setting PORF");
                    rcu.WriteDoubleWord(0, 1);
                    Equal(0x102, rcu.ReadDoubleWord(0), "clearing POR_LVD leaves simultaneous software and pin causes");
                }
                finally
                {
                    rcu.ResetPinReleased -= CountPinRelease;
                }
            }

            public void CheckLowPowerAcknowledgeTimeout()
            {
                const uint lowPowerAcknowledge = 1u << 19, softwareReset = 1u << 8;
                const uint powerOn = 1u << 31, goNoGo11 = 1u << 23;
                BeginResetSequence();
                pcu.WriteDoubleWord(0, powerOn);
                pcu.OnGPIO(4, true);
                pcu.OnGPIO(4, false);

                rcu.ReportLowPowerAcknowledgeTimeout();
                RunFor(20_000);
                CheckResetHistory(lowPowerAcknowledge);
                Expect(rcu.WasInternalReset && !rcu.WasPowerDownWake,
                    "LPACK is an internal reset rather than wake from PowerDown");
                Equal(goNoGo11, pcu.ReadDoubleWord(0), "LPACK preserves Go/NoGo and leaves PORF clear");

                rcu.WriteDoubleWord(0, lowPowerAcknowledge);
                rcu.OnGPIO(0, true);
                rcu.ReportLowPowerAcknowledgeTimeout();
                RunFor(20_000);
                CheckResetHistory(lowPowerAcknowledge, lowPowerAcknowledge | softwareReset);
                rcu.WriteDoubleWord(0, lowPowerAcknowledge);
                Equal(softwareReset, rcu.ReadDoubleWord(0), "clearing LPACK preserves another reset cause");
                Console.WriteLine("Qualified LPACK reset attribution checks passed");
            }

            public void CheckPinOutput()
            {
                BeginResetSequence();
                const uint resetDefaults = 0x2ff00;
                const uint outputEnable = 1u << 16;
                var transitions = new List<bool>();
                void ObserveOutput(bool pulledLow) => transitions.Add(pulledLow);
                rcu.ResetPinPullLow.AddStateChangedHook(ObserveOutput);
                try
                {
                    rcu.OnGPIO(0, true);
                    RunFor(100_000);
                    Expect(transitions.Count == 0, "default RPFR leaves RESET_b output released during software reset");
                    rcu.WriteDoubleWord(0, 0x100);

                    WritePinFilter(resetDefaults | outputEnable);
                    Equal(resetDefaults | outputEnable, rcu.ReadDoubleWord(4), "RPFR reads back the output enable bit");
                    RunFor(100_000);
                    Expect(transitions.Count == 0, "enabling RESET_b output does not pull the pad low without a reset");
                    rcu.OnGPIO(0, true);
                    RunFor(100_000);
                    Expect(transitions.SequenceEqual(new[] { true, false }),
                        "enabled RESET_b output pulls low and releases during software reset");
                    Equal(0x100, rcu.ReadDoubleWord(0), "driving RESET_b preserves software reset attribution");
                    Equal(resetDefaults, rcu.ReadDoubleWord(4), "software reset restores the disabled output default");
                    rcu.OnGPIO(0, true);
                    RunFor(100_000);
                    Expect(transitions.Count == 2 && !rcu.ResetPinPullLow.IsSet,
                        "a subsequent software reset leaves the pad released");
                }
                finally
                {
                    rcu.ResetPinPullLow.RemoveStateChangedHook(ObserveOutput);
                }
            }

            public void CheckPackageResetInput()
            {
                var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
                const uint pinReset = 1u << 1;
                const uint resetInputEnable = 1u << 17;
                const uint filterDefaults = 0xff00;
                BeginResetSequence();
                gpioa.OnGPIO(ResetPad, true);
                bus.WriteDoubleWord(ResetPadMux, ResetPadFunction);

                WritePinFilter(filterDefaults);
                gpioa.OnGPIO(ResetPad, false);
                RunFor(20_000);
                CheckClockAndReason(true, 0, "RSTPIN_IBE clear ignores assertion on PA5 ALT7");
                gpioa.OnGPIO(ResetPad, true);
                RunFor(20_000);
                CheckResetHistory();

                WritePinFilter(filterDefaults | resetInputEnable);
                gpioa.OnGPIO(ResetPad, false);
                RunFor(20_000);
                CheckClockAndReason(false, 0, "PA5 ALT7 low holds the CPU in reset");
                CheckResetHistory();
                gpioa.OnGPIO(ResetPad, true);
                RunFor(20_000);
                CheckClockAndReason(true, pinReset, "PA5 ALT7 release restarts the CPU");
                CheckResetHistory(pinReset);
                Console.WriteLine("PA5 ALT7 input sets RSSR.PIN once");
            }

            public void CheckPackageResetOutput()
            {
                var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
                const uint gpioaInput = 0x40011010;
                const uint pullUp = 3, resetPadBit = 1u << ResetPad;
                const uint outputEnable = 1u << 16, softwareReset = 1u << 8;
                BeginResetSequence();
                gpioa.ReleaseExternalInput(ResetPad);
                bus.WriteDoubleWord(ResetPadMux, ResetPadFunction | pullUp);
                WritePinFilter(rcu.ReadDoubleWord(4) | outputEnable);
                Equal(resetPadBit, bus.ReadDoubleWord(gpioaInput) & resetPadBit, "PA5 ALT7 is pulled high before reset");

                var padSamples = new List<uint>();
                void ObserveOutput(bool pulledLow)
                {
                    if(pulledLow)
                    {
                        padSamples.Add(bus.ReadDoubleWord(gpioaInput) & resetPadBit);
                    }
                }
                rcu.ResetPinPullLow.AddStateChangedHook(ObserveOutput);
                try
                {
                    rcu.OnGPIO(0, true);
                    RunFor(100_000);
                    Equal(1, (uint)padSamples.Count, "software reset asserts the PA5 output once");
                    Equal(0, padSamples[0], "RSTPIN_OBEN drives PA5 ALT7 low against its pull-up");
                    CheckResetHistory(softwareReset);
                    Expect(!rcu.ResetPinPullLow.IsSet, "the reset controller releases its output");

                    bus.WriteDoubleWord(ResetPadMux, ResetPadFunction | pullUp);
                    Equal(resetPadBit, bus.ReadDoubleWord(gpioaInput) & resetPadBit, "PA5 is released when ALT7 is reselected");
                    Equal(softwareReset, rcu.ReadDoubleWord(0), "driving PA5 does not add RSSR.PIN");
                }
                finally
                {
                    rcu.ResetPinPullLow.RemoveStateChangedHook(ObserveOutput);
                }
                Console.WriteLine("PA5 ALT7 output preserves RSSR.SW");
            }

            public void CheckClockMonitor()
            {
                const uint control = 0x4007c040, status = 0x4007c044;
                const uint slowBusHigh = 0x4007c048, fastRcHigh = 0x4007c050, fastRcLow = 0x4007c054;
                const uint externalCrystalControl = 0x4007c018;
                const uint slowBus = 1, fastRc = 2, fastRcReset = fastRc << 8, fastRcExternalRef = fastRc << 16;
                const uint scuIrq = 1u << (57 - 32), nvicPending = 0xe000e204;
                Equal(0, bus.ReadDoubleWord(control), "CMU channels are disabled after reset");
                Equal(0xffff, bus.ReadDoubleWord(slowBusHigh), "CMUCMP0_HIGH reset value");
                bus.WriteDoubleWord(control, 0xfffffff0);
                Equal(0x70f00, bus.ReadDoubleWord(control), "CMU_CTRL masks reserved bits");
                bus.WriteDoubleWord(slowBusHigh, 0xffff00ff);
                bus.WriteDoubleWord(fastRcHigh, 1024);
                bus.WriteDoubleWord(fastRcLow, 1024);
                Equal(255, bus.ReadDoubleWord(slowBusHigh), "CMU high limit is 16 bits");
                bus.WriteDoubleWord(control, slowBus | fastRc);
                RunFor(10_000);
                Equal(0, bus.ReadDoubleWord(status), "CMU waits for the reference window before reporting a range error");
                RunFor(1000);
                Equal(slowBus, bus.ReadDoubleWord(status), "24 MHz SLOW_BUS exceeds 255 cycles; 96 MHz FIRC equals 1024");
                Equal(scuIrq, bus.ReadDoubleWord(nvicPending) & scuIrq, "CMU range failure pends SCU IRQ57");
                Expect(scu.ClockMonitorIRQ.IsSet, "CMU flag asserts the shared SCU IRQ");

                bus.WriteDoubleWord(fastRcHigh, 1100);
                bus.WriteDoubleWord(fastRcLow, 1025);
                RunFor(11_000);
                Equal(slowBus | fastRc, bus.ReadDoubleWord(status), "CMU flags a count below the low limit independently");
                bus.WriteDoubleWord(slowBusHigh, 256);
                bus.WriteDoubleWord(status, slowBus);
                Equal(fastRc, bus.ReadDoubleWord(status), "CMUSTS W1C preserves another channel's latched error");
                Expect(scu.ClockMonitorIRQ.IsSet, "another latched error holds the shared IRQ");

                bus.WriteDoubleWord(externalCrystalControl, 0x1811); // Enable the 16 MHz FXOSC reference.
                RunFor(500_000);
                bus.WriteDoubleWord(fastRcLow, 768);
                bus.WriteDoubleWord(fastRcHigh, 768);
                bus.WriteDoubleWord(control, fastRc | fastRcExternalRef);
                bus.WriteDoubleWord(status, fastRc);
                RunFor(11_000);
                Equal(0, bus.ReadDoubleWord(status), "using 16 MHz FXOSC makes FIRC equal 768 cycles");
                Expect(!scu.ClockMonitorIRQ.IsSet, "clearing the last flag lowers the shared IRQ");

                bus.WriteDoubleWord(slowBusHigh, 255);
                bus.WriteDoubleWord(control, slowBus);
                RunFor(11_000);
                Equal(slowBus, bus.ReadDoubleWord(status), "another range flag is pending before the reset request");
                BeginResetSequence();
                bus.WriteDoubleWord(control, fastRc | fastRcReset); // SIRC makes FIRC exceed 768, request reset.
                RunFor(50_000);
                CheckResetHistory(0x20000);
                Equal(0, bus.ReadDoubleWord(control), "CMU reset disables monitoring");
                Equal(slowBus | fastRc, bus.ReadDoubleWord(status), "MCAL initialization can read the flags after CMU reset");
                bus.WriteDoubleWord(status, fastRc);
                Equal(slowBus, bus.ReadDoubleWord(status), "W1C clears only the selected retained flag");
                machine.Reset();
                CheckResetHistory(0x20000, 1);
                Equal(0, bus.ReadDoubleWord(status), "cold reset clears the retained range flag");
                Console.WriteLine("CMU clock range, IRQ and reset checks passed");
            }

            public void CheckQualifiedClockLoss()
            {
                const uint control = 0x4007c040, status = 0x4007c044;
                const uint externalCrystalControl = 0x4007c018;
                const int pllChannel = 2, fastCrystalChannel = 3;
                const uint pllEnable = 1u << pllChannel;
                const uint pllLoss = pllEnable << 16, pllReferenceLoss = pllEnable << 8;
                const uint crystalEnable = 1u << fastCrystalChannel;
                const uint crystalResetEnable = crystalEnable << 8, crystalReferenceLoss = 1u << 11;
                const uint scuIrq = 1u << (57 - 32), nvicPending = 0xe000e204;
                BeginResetSequence();
                bus.WriteDoubleWord(externalCrystalControl, 0x1811); // Keep FXOSC running during the SIRC reference fault.
                RunFor(500_000);

                bus.WriteDoubleWord(control, pllEnable);
                scu.ReportClockLoss(fastCrystalChannel);
                Equal(0, bus.ReadDoubleWord(status), "a disabled CMU channel ignores a qualified loss event");
                scu.ReportClockLoss(pllChannel);
                Equal(pllLoss, bus.ReadDoubleWord(status), "qualified PLL loss sets CMU2_LOSC");
                scu.ReportReferenceClockLoss(pllChannel);
                Equal(pllLoss | pllReferenceLoss, bus.ReadDoubleWord(status), "qualified reference loss adds CMU2_LOSR");
                Equal(scuIrq, bus.ReadDoubleWord(nvicPending) & scuIrq, "both loss types share SCU IRQ57");
                RunFor(20_000);
                CheckResetHistory();
                bus.WriteDoubleWord(status, pllLoss);
                Equal(pllReferenceLoss, bus.ReadDoubleWord(status), "W1C distinguishes clock loss from reference loss");
                Expect(scu.ClockMonitorIRQ.IsSet, "another loss flag keeps SCU IRQ asserted");

                bus.WriteDoubleWord(control, crystalEnable | crystalResetEnable);
                scu.ReportReferenceClockLoss(fastCrystalChannel);
                RunFor(20_000);
                CheckResetHistory(0x20000);
                Equal(pllReferenceLoss | crystalReferenceLoss, bus.ReadDoubleWord(status), "CMU reset retains both LOSR flags");
                Console.WriteLine("CMU qualified clock and reference loss checks passed");
            }

            public void CheckCoincidentClockMonitorAndLowPowerReset()
            {
                const uint control = 0x4007c040, status = 0x4007c044;
                const uint pllMonitorEnable = 1u << 2, pllResetEnable = 1u << 10, pllClockLoss = 1u << 18;
                const uint clockMonitor = 1u << 17, lowPowerAcknowledge = 1u << 19;
                const ulong referenceFrequency = 12_000_000, referenceCycles = 128;
                BeginResetSequence();
                bus.WriteDoubleWord(status, uint.MaxValue);

                var timeout = new LimitTimer(machine.ClockSource, referenceFrequency, rcu, "coincident LPACK timeout",
                    limit: referenceCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                timeout.LimitReached += rcu.ReportLowPowerAcknowledgeTimeout;
                // The PLL is stopped after the previous reset. Synchronize LPACK with CMU2's loss of clock.
                bus.WriteDoubleWord(control, pllMonitorEnable | pllResetEnable);
                timeout.Enabled = true;
                RunFor(10_000);
                CheckResetHistory();
                Equal(0, bus.ReadDoubleWord(status), "CMU2 has not completed the loss-of-clock window");
                RunFor(10_000);
                CheckResetHistory(clockMonitor | lowPowerAcknowledge);
                Equal(pllClockLoss, bus.ReadDoubleWord(status), "coincident LPACK preserves CMU2's diagnostic latch");
                Equal(0, bus.ReadDoubleWord(control), "the combined reset disables CMU2 before boot diagnostics");
                bus.WriteDoubleWord(status, pllClockLoss);
                Equal(0, bus.ReadDoubleWord(status), "the boot diagnostic can acknowledge the latched CMU2 fault");

                rcu.WriteDoubleWord(0, clockMonitor | lowPowerAcknowledge);
                rcu.ReportLowPowerAcknowledgeTimeout();
                RunFor(20_000);
                CheckResetHistory(clockMonitor | lowPowerAcknowledge, lowPowerAcknowledge);
                Equal(0, bus.ReadDoubleWord(status), "a subsequent LPACK does not relatch the acknowledged clock loss");
            }

            public void CheckDebugReset()
            {
                const uint debugReset = 1u << 9, softwareReset = 1u << 8;
                const uint powerOn = 1u << 31, goNoGo11 = 1u << 23;
                BeginResetSequence();
                pcu.WriteDoubleWord(0, powerOn);
                pcu.OnGPIO(4, true);
                pcu.OnGPIO(4, false);

                rcu.RequestDebugReset();
                RunFor(20_000);
                CheckResetHistory(debugReset);
                Expect(rcu.WasInternalReset, "debugger reset is an internal reset");
                Equal(goNoGo11, pcu.ReadDoubleWord(0), "debugger reset preserves Go/NoGo and leaves PORF clear");
                rcu.WriteDoubleWord(0, debugReset);
                Equal(0, rcu.ReadDoubleWord(0), "RSSR.DBG is cleared by writing one");

                rcu.OnGPIO(0, true);
                rcu.RequestDebugReset();
                RunFor(20_000);
                CheckResetHistory(debugReset, debugReset | softwareReset);
                rcu.WriteDoubleWord(0, debugReset);
                Equal(softwareReset, rcu.ReadDoubleWord(0), "clearing DBG preserves another reset cause");
                Console.WriteLine("Debugger reset attribution and power status retention checks passed");
            }

            private void BeginResetSequence()
            {
                resets.Clear();
                rcu.WriteDoubleWord(0, uint.MaxValue);
            }

            private void WritePinFilter(uint value)
                => bus.WriteDoubleWord(RcuBase + 4, value);

            private void CheckClockAndReason(bool clocked, uint reason, string description)
            {
                Expect(cpu.Clocked == clocked, $"{description}, expected Clocked={clocked}");
                Equal(reason, rcu.ReadDoubleWord(0), $"{description}, RSSR");
            }

            private void CheckResetHistory(params uint[] expected)
            {
                if(!resets.SequenceEqual(expected))
                {
                    throw new RecoverableException($"Expected RSSR sequence [{Format(expected)}], got [{Format(resets)}]");
                }
            }

            private static string Format(IEnumerable<uint> values) => string.Join(", ", values.Select(value => $"0x{value:x}"));

            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly YuntuResetController rcu;
            private readonly YuntuPowerController pcu;
            private readonly YuntuSystemClock scu;
            private readonly List<uint> resets = new List<uint>();
        }

        private static void SeedRegisterFile(IBusController bus)
        {
            for(uint index = 0; index < RegisterFileWords; index++)
            {
                bus.WriteDoubleWord(RegisterFileBase + sizeof(uint) * index, RegisterFilePattern + index);
            }
            bus.WriteWord(RegisterFileBase + 4, 0x375a);
            bus.WriteByte(RegisterFileBase + 27, 0x7c);
            CheckRegisterFile(bus);
        }

        private static void CheckRegisterFile(IBusController bus, bool cleared = false)
        {
            for(uint index = 0; index < RegisterFileWords; index++)
            {
                var pattern = index switch
                {
                    1 => 0xa1b2375au,
                    6 => 0x7cb2c3dau,
                    _ => RegisterFilePattern + index,
                };
                Equal(cleared ? 0 : pattern, bus.ReadDoubleWord(RegisterFileBase + sizeof(uint) * index), $"REGFILE.DR{index}");
            }
            Equal(cleared ? 0u : 0x375a, bus.ReadWord(RegisterFileBase + 4), "REGFILE.DR1 low halfword");
            Equal(cleared ? 0u : 0xa1b2, bus.ReadWord(RegisterFileBase + 6), "REGFILE.DR1 high halfword");
            Equal(cleared ? 0u : 0x7c, bus.ReadByte(RegisterFileBase + 27), "REGFILE.DR6 high byte");
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Equal(uint expected, uint actual, string description)
            => Expect(expected == actual, $"{description}, expected 0x{expected:x}, got 0x{actual:x}");

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }

        internal const uint ResetCode = 0x100;
        private const string DeepSleepHandler = "ldr r2, =0xe000ed10\nmovs r3, #4\nstr r3, [r2]\nwfi\nb .";
        private const ulong PowerOnDelayNs = 350_000;
        private const uint StartupRetention = 0x1ffffc00;
        private const int StartupRetentionBytes = 0x400;
        private const uint RcuBase = 0x4007f000, RegisterFileBase = 0x40061000;
        private const uint RegisterFileWords = 8, RegisterFilePattern = 0xa1b2c3d4;
        private const int ResetPad = 5;
        private const uint ResetPadMux = 0x40012000 + ResetPad * sizeof(uint), ResetPadFunction = 7u << 8;
    }
}
