using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuPTUTests
    {
        public static void CheckYuntuPTU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckExternalRisingEdge(machine);
            CheckClockPhase(machine);
            CheckBusClockDivision(machine);
            CheckDeepSleepClock(machine);
            CheckSoftwareTriggerLoad(machine);
            CheckModulusLoadAfterCounterPassed(machine);
            CheckEitherLoadEvent(machine);
            CheckPrescaler(machine);
            CheckDMARequest(machine);
            CheckDMARequestAfterIRQReconfiguration(machine);
            CheckSimultaneousCompareFlags(machine);
            CheckResetDuringPretrigger(machine);
            CheckDelayBypass(machine);
            CheckADCPretriggers(machine);
            CheckOverlappingADCPretriggers(machine);
            CheckOneShotPulseLevel(machine);
            CheckADCTriggeredDMA(machine);
            CheckACMPWindowFromPulse(machine);
            CheckQueuedCompareAfterResetAndGate(machine);
            Console.WriteLine("PTU trigger and timing checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPTUResetDuringPretrigger(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckResetDuringPretrigger(machine);
            CheckQueuedCompareAfterResetAndGate(machine);
            Console.WriteLine("PTU0 software reset cancels pending pretriggers");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPTUConcurrentClockChange(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint slowBusDividedByFour = FastBus12MHz | 3, fastBus6MHz = 0x00010701, divideByTwo = 1 << 2;
            CheckConcurrentCompare(machine, 500, _ => SetDividers(slowBusDividedByFour));
            CheckConcurrentCompare(machine, 1_000, _ => SetDividers(fastBus6MHz));
            CheckConcurrentCompare(machine, 500, units => Array.ForEach(units, ptu => ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel)));
            CheckConcurrentCompare(machine, 1_000, units => Array.ForEach(units, ptu => ptu.WriteDoubleWord(Prescaler, divideByTwo)));
            Console.WriteLine("Both PTUs deliver a simultaneous compare before the new interval begins");
            Environment.ExitCode = 0;

            void SetDividers(uint value)
            {
                machine.SystemBus.WriteDoubleWord(ClockDividers, value);
                Expect(machine.SystemBus.ReadDoubleWord(ClockDividers), value, "the first pretrigger changes the dividers");
            }
        }

        private static void CheckConcurrentCompare(IMachine machine, ulong remainingNs, Action<YuntuProgrammableTriggerUnit[]> onFirst)
        {
            const uint compare = 6, modulo = 12, softwareReset = 2;
            const uint sircEnabled = 0x201, hardwareTrigger = 1 << 11, empty = 1 << 6;
            var bus = machine.SystemBus;
            var units = new[] { ResetPTU0(machine), (YuntuProgrammableTriggerUnit)machine["sysbus.ptu1"] };
            bus.WriteDoubleWord(PTU1Clock, Enable | softwareReset);
            bus.WriteDoubleWord(PTU1Clock, Enable);
            foreach(var clock in new[] { ADC0Clock, ADC1Clock })
            {
                bus.WriteDoubleWord(clock, sircEnabled | softwareReset);
                bus.WriteDoubleWord(clock, sircEnabled);
            }
            ((YuntuADC)machine["sysbus.adc0"]).SetSample(3, 0x789);
            ((YuntuADC)machine["sysbus.adc1"]).SetSample(4, 0x345);
            ConfigureADC(machine, ADC0, 3, hardwareTrigger);
            ConfigureADC(machine, ADC1, 4, hardwareTrigger);
            RunFor(1_000);

            uint edges = 0;
            void OnPretrigger(bool high)
            {
                if(high && ++edges == 1)
                {
                    onFirst(units);
                }
            }

            try
            {
                foreach(var ptu in units)
                {
                    ((GPIO)ptu.Connections[0]).AddStateChangedHook(OnPretrigger);
                    ptu.WriteDoubleWord(Modulo, modulo);
                    ptu.WriteDoubleWord(InterruptDelay, compare);
                    ptu.WriteDoubleWord(InterruptEnable, 1);
                    ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
                    ptu.WriteDoubleWord(ChannelDelay, compare);
                    ptu.WriteDoubleWord(Control, StartSoftware);
                }
                RunFor(499);
                Expect(edges, 0, "both PTUs wait for the sixth fast bus tick");
                RunFor(1);
                Expect(edges, 2, "both PTU pretriggers fire at 500 ns");
                foreach(var ptu in units)
                {
                    Expect(ptu.ReadDoubleWord(Counter), compare, "the fast bus counter reaches the shared compare");
                    Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag,
                        "each PTU asserts its IRQ and CH0 flag at 500 ns");
                }
                RunFor(remainingNs - 1);
                foreach(var ptu in units)
                {
                    Expect(ptu.ReadDoubleWord(Counter), modulo - 1, "the remaining counts use the configured rate");
                }
                RunFor(1);
                foreach(var ptu in units)
                {
                    Expect(ptu.ReadDoubleWord(Counter), 0, "both PTUs stop at the new rollover deadline");
                }
                Expect(edges, 2, "neither pretrigger repeats at rollover");

                // Four sampling and twelve conversion cycles at 12 MHz, independent of the PTU clock.
                RunFor(1_333 - remainingNs);
                Expect((bus.ReadDoubleWord(ADC0) & bus.ReadDoubleWord(ADC1) & empty) != 0,
                    "both ADCs wait for the sixteenth SIRC cycle");
                RunFor(1);
                Expect(bus.ReadDoubleWord(ADC0 + ADCData), 0x30789, "PTU0 delivers the ADC0 pretrigger on time");
                Expect(bus.ReadDoubleWord(ADC1 + ADCData), 0x40345, "PTU1 delivers the ADC1 pretrigger on time");
            }
            finally
            {
                foreach(var ptu in units)
                {
                    ((GPIO)ptu.Connections[0]).RemoveStateChangedHook(OnPretrigger);
                }
            }
        }

        public static void CheckYuntuPTUFractionalPLLDeadline(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong clockSource = 0x4007c000, clockStatus = clockSource + 8, pllControl = clockSource + 0x20;
            const uint pllSource = 1, pllLocked = 1u << 5, sourceMask = 3;
            const uint fastBusDivideByThree = 2u << 8, compare = 5_000;
            const ulong deadline = 700_000_000;
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            bus.WriteDoubleWord(ClockDividers, fastBusDivideByThree);
            // 96 MHz FIRC / 7 * 16 / 2 gives a PLL rate of 768,000,000/7 Hz.
            bus.WriteDoubleWord(pllControl, 0x000f0611);
            bus.WriteDoubleWord(clockSource, pllSource);
            RunFor(400_000);
            Expect(bus.ReadDoubleWord(clockStatus) & (sourceMask | pllLocked), pllSource | pllLocked,
                "the fractional PLL is locked and selected");

            ptu.WriteDoubleWord(Prescaler, 0x1f); // 5120 fast-bus cycles per count.
            ptu.WriteDoubleWord(Modulo, compare + 1);
            ptu.WriteDoubleWord(InterruptDelay, compare);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelDelay, compare);
            ptu.WriteDoubleWord(Control, StartSoftware);

            // FAST_BUS_CLK is 256,000,000/7 Hz, and 5000 * 5120 bus cycles take exactly 700 ms.
            RunFor(deadline - 1);
            Expect(ptu.ReadDoubleWord(Counter), compare - 1, "the fractional-clock compare waits through the last nanosecond");
            Expect(!ptu.IRQ.IsSet && ptu.ReadDoubleWord(ChannelStatus) == 0,
                "IRQ and CH0 pretrigger stay low before the compare");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), compare, "the fast-bus compare arrives at the exact fractional PLL deadline");
            Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag,
                "IRQ and CH0 pretrigger assert together at the exact compare");
            Console.WriteLine("PTU fast-bus deadline retains the PLL clock ratio");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPTUGuestStatus(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var ptu = ResetPTU0(machine);
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000800;
            const uint start = StartSoftware | Continuous;
            const uint loadAtRollover = Enable | Continuous | SoftwareSource | LoadAtRollover;
            ptu.WriteDoubleWord(Prescaler, 1); // 12 MHz fast bus / 10, or 833 1/3 ns per count.
            ptu.WriteDoubleWord(Modulo, 5);
            ptu.WriteDoubleWord(InterruptDelay, 2);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelDelay, 1);
            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(code, $@"
ldr r0, ={PTU0}
ldr r1, ={observations}
movs r2, #{start}
str r2, [r0]
.rept 20
nop
.endr
ldr r3, [r0, #{ChannelStatus}]
str r3, [r1]
ldr r3, [r0, #{Status}]
str r3, [r1, #4]
.rept 105
nop
.endr
ldr r3, [r0, #{ChannelStatus}]
str r3, [r1, #8]
ldr r3, [r0, #{Status}]
str r3, [r1, #12]
.rept 75
nop
.endr
ldr r3, [r0, #{Status}]
str r3, [r1, #16]
movs r3, #7
str r3, [r0, #{Modulo}]
movs r2, #{loadAtRollover | LoadPending}
str r2, [r0]
ldr r3, [r0]
str r3, [r1, #20]
ldr r3, [r0, #{Modulo}]
str r3, [r1, #24]
.rept 260
nop
.endr
ldr r3, [r0]
str r3, [r1, #28]
ldr r3, [r0, #{Modulo}]
str r3, [r1, #32]
b .
");
            for(var address = observations; address <= observations + 32; address += 4)
            {
                bus.WriteDoubleWord(address, uint.MaxValue);
            }
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            Expect(bus.ReadDoubleWord(observations), 0, "guest reads CHSTS before the first compare");
            Expect(bus.ReadDoubleWord(observations + 4), 0, "guest reads STS before the first compare");
            Expect(bus.ReadDoubleWord(observations + 8), Channel0Flag, "guest reads CHF between the channel and interrupt compares");
            Expect(bus.ReadDoubleWord(observations + 12), 0, "guest reads IF clear before its compare");
            Expect(bus.ReadDoubleWord(observations + 16), 1, "guest reads IF set after its compare");
            Expect(bus.ReadDoubleWord(observations + 20), loadAtRollover | LoadPending, "guest reads LDOK set before MOD");
            Expect(bus.ReadDoubleWord(observations + 24), 5, "guest reads the old effective MOD before rollover");
            Expect(bus.ReadDoubleWord(observations + 28), loadAtRollover, "guest reads LDOK clear after MOD");
            Expect(bus.ReadDoubleWord(observations + 32), 7, "guest reads the new effective MOD after rollover");
            Console.WriteLine("PTU guest register timing checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuPTUGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, handler = 0x20000200, observations = 0x20000800;
            const uint stack = 0x20003000, faultStatus = 0xe000ed28, unread = 0xa5, completed = 0x5a;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var ptu = ResetPTU0(machine);
            cpu.IsHalted = true;
            ptu.WriteDoubleWord(Prescaler, 0x1f); // 5120 cycles at 12 MHz per count.
            ptu.WriteDoubleWord(Modulo, 8);
            ptu.WriteDoubleWord(InterruptDelay, 1);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(500_000);
            Expect(ptu.ReadDoubleWord(Counter) == 1 && ptu.ReadDoubleWord(Status) == 1 && ptu.IRQ.IsSet,
                "the first count raises IF before IPC70 closes");
            bus.WriteDoubleWord(PTU0Clock, 0);
            Expect(bus.ReadDoubleWord(PTU0Clock), 0, "IPC70 is closed before the guest starts");
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            bus.WriteDoubleWord(observations, 0);
            bus.WriteDoubleWord(observations + 20, 0);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={PTU0}
ldr r2, ={observations}
movs r1, #{unread}
ldr.n r1, [r0, #{Counter}]
str r1, [r2, #4]
movs r1, #1
str.n r1, [r0, #{Status}]
ldr r3, ={PTU0Clock}
str r1, [r3]
ldr r1, [r0, #{Counter}]
str r1, [r2, #8]
ldr r1, [r0, #{Status}]
str r1, [r2, #12]
movs r1, #1
str r1, [r0, #{Status}]
ldr r1, [r0, #{Status}]
str r1, [r2, #16]
movs r1, #{completed}
str r1, [r2, #20]
wfi
b .");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={observations}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #5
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
            cpu.SP = stack;
            cpu.PC = entry | 1;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            try
            {
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            var faultCount = bus.ReadDoubleWord(observations);
            var ipc = bus.ReadDoubleWord(PTU0Clock);
            Expect(bus.ReadDoubleWord(observations + 20) == completed,
                $"the guest finishes its PTU0 accesses (PC=0x{cpu.PC.RawValue:x}, IPC70=0x{ipc:x}, faults={faultCount})");
            Expect(faultCount, 2, "CNT load and STS store with IPC70 closed each fault");
            CheckFault(observations + 32, Counter, "CNT load");
            CheckFault(observations + 64, Status, "STS store");
            Expect(bus.ReadDoubleWord(observations + 4), unread, "the faulting load leaves its destination register unchanged");
            Expect(ipc, 1, "the guest enables only the PTU0 bus clock");
            Expect(bus.ReadDoubleWord(observations + 8), 1, "reopening the gate exposes the retained counter");
            Expect(bus.ReadDoubleWord(observations + 12), 1, "the faulting store preserves the pending IF flag");
            Expect(bus.ReadDoubleWord(observations + 16) == 0 && !ptu.IRQ.IsSet,
                "the same W1C store clears IF and IRQ with the bus clock enabled");
            Console.WriteLine("PTU0 guest register access requires the IPC70 bus clock");
            Environment.ExitCode = 0;

            void CheckFault(ulong record, uint offset, string operation)
            {
                Expect(bus.ReadDoubleWord(record), 3, $"the {operation} raises HardFault");
                Expect(bus.ReadDoubleWord(record + 4) & 0xff00, 0x8200, $"the {operation} causes a precise BusFault");
                Expect(bus.ReadDoubleWord(record + 8), (uint)PTU0 + offset, $"BFAR identifies the address of the {operation}");
            }
        }

        public static void CheckYuntuPTUStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000800;
            const ulong faultStatus = 0xe000ed28;
            const uint newPrescaler = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];

            CheckStores("scalar STR", @"
str r1, [r0]
str r2, [r0, #4]
adds r0, #8");
            CheckStores("STMIA", "stmia.w r0!, {r1-r2}");
            Console.WriteLine("Guest STMIA triggers the PTU once and writes back its base");
            Environment.ExitCode = 0;

            void CheckStores(string operation, string stores)
            {
                machine.Reset();
                var ptu = ResetPTU0(machine);
                var pretrigger = (GPIO)ptu.Connections[0];
                uint pulses = 0;
                ptu.WriteDoubleWord(Modulo, 500);
                ptu.WriteDoubleWord(ChannelControl, 1); // Enable channel 0 with its compare delay bypassed.
                ptu.WriteDoubleWord(ChannelDelay, 250);

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                for(var offset = 0u; offset <= 8; offset += 4)
                {
                    bus.WriteDoubleWord(observations + offset, uint.MaxValue);
                }
                cpu.AssembleBlock(code, $@"
ldr r0, ={PTU0}
movs r1, #{StartSoftware}
movs r2, #{newPrescaler}
{stores}
ldr r3, ={observations}
str r0, [r3]
ldr r4, ={PTU0}
ldr r5, [r4, #{Prescaler}]
str r5, [r3, #4]
mrs r5, ipsr
str r5, [r3, #8]
wfi
b .");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                pretrigger.AddStateChangedHook(CountPulse);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                try
                {
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    pretrigger.RemoveStateChangedHook(CountPulse);
                }

                Expect(pulses, 1, $"{operation} emits one bypassed PTU0 pretrigger");
                Expect(bus.ReadDoubleWord(observations), (uint)PTU0 + 8, $"{operation} retires with the base advanced by two words");
                Expect(bus.ReadDoubleWord(observations + 4), newPrescaler, $"{operation} commits the prescaler write");
                Expect(bus.ReadDoubleWord(observations + 8) == 0 && bus.ReadDoubleWord(faultStatus) == 0,
                    $"{operation} finishes in thread mode without a fault");

                void CountPulse(bool level)
                {
                    if(level)
                    {
                        pulses++;
                    }
                }
            }
        }

        private static void CheckExternalRisingEdge(IMachine machine)
        {
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            void Write(ulong offset, uint value) => bus.WriteDoubleWord(PTU0 + offset, value);
            uint Read(ulong offset) => bus.ReadDoubleWord(PTU0 + offset);

            bus.WriteDoubleWord(TMUClock, 1);
            Write(Modulo, 20);
            Write(ChannelDelay, 8);
            Write(ChannelControl, 0x101);
            Write(Control, Enable | SoftwareSource | SoftwareTrigger);
            bus.WriteDoubleWord(TMUToPTU0, 1);
            RunFor(400);
            Expect(Read(Counter), 4, "one-shot running from software trigger");

            Write(Modulo, 12);
            Write(ChannelDelay, 6);
            Write(Control, Enable | LoadAtTrigger | LoadPending);
            ptu.OnGPIO(0, true);
            Expect(Read(Control), Enable | LoadAtTrigger | LoadPending, "held-high input leaves LDOK pending");
            Expect(Read(Modulo), 20, "held-high input leaves the active modulus");
            Expect(Read(ChannelDelay), 8, "held-high input leaves the active pretrigger delay");
            bus.WriteDoubleWord(TMUToPTU0, 0);
            Expect(Read(Control), Enable | LoadAtTrigger | LoadPending, "falling edge leaves LDOK pending");
            bus.WriteDoubleWord(TMUToPTU0, 1);
            Expect(Read(Control), Enable | LoadAtTrigger, "rising edge consumes LDOK");
            Expect(Read(Modulo), 12, "rising edge loads the modulus");
            Expect(Read(ChannelDelay), 6, "rising edge loads the pretrigger delay");
            Expect(Read(Counter), 4, "rising edge preserves the running counter");

            RunFor(99);
            Expect(Read(ChannelStatus), 0, "before the original sixth tick");
            RunFor(1);
            Expect(Read(ChannelStatus), 0x10000, "new delay matches on the original sixth tick");
            RunFor(500);
            Expect(Read(Counter), 0, "one-shot ends at the loaded modulus");

            ptu.OnGPIO(0, true);
            RunFor(100);
            Expect(Read(Counter), 0, "held-high input leaves a completed one-shot stopped");
            bus.WriteDoubleWord(TMUToPTU0, 0);
            bus.WriteDoubleWord(TMUToPTU0, 1);
            RunFor(100);
            Expect(Read(Counter), 1, "a later rising edge starts the next one-shot");
        }

        private static void CheckClockPhase(IMachine machine)
        {
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            ptu.WriteDoubleWord(Modulo, 7);
            ptu.WriteDoubleWord(InterruptDelay, 4);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
            ptu.WriteDoubleWord(ChannelDelay, 2);
            ptu.WriteDoubleWord(ChannelDelay + 4, 6);
            ptu.WriteDoubleWord(PulseEnable, 1);
            ptu.WriteDoubleWord(PulseDelay, 0x30001);
            ptu.WriteDoubleWord(Control, StartSoftware | Continuous);
            RunFor(83);
            Expect(!ptu.Pulse.IsSet && ptu.ReadDoubleWord(Counter) == 0, "before the first 12 MHz tick");
            RunFor(1);
            Expect(ptu.Pulse.IsSet && ptu.ReadDoubleWord(Counter) == 1, "pulse rises on the first tick");
            RunFor(82);
            Expect(ptu.ReadDoubleWord(ChannelStatus) == 0 && ptu.ReadDoubleWord(Counter) == 1,
                "before the second tick");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag && ptu.ReadDoubleWord(Counter) == 2,
                "channel 0 flag at the second tick");
            RunFor(33);
            bus.WriteDoubleWord(PTU0Clock, 0);
            RunFor(1_000);
            Expect(ptu.Pulse.IsSet && ptu.ReadDoubleWord(Counter) == 2, "clock gate pauses the active pulse");
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
            bus.WriteDoubleWord(PTU0Clock, Enable);
            RunFor(49);
            Expect(ptu.Pulse.IsSet, "pulse persists before the third active tick");
            RunFor(1);
            Expect(!ptu.Pulse.IsSet && ptu.ReadDoubleWord(Counter) == 3, "pulse falls at the third active tick");
            RunFor(83);
            Expect(!ptu.IRQ.IsSet, "IRQ remains low before the fourth tick");
            RunFor(1);
            Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(Counter) == 4, "IRQ rises on the fourth tick");
            RunFor(165);
            Expect(ptu.ReadDoubleWord(ChannelStatus), Channel0Flag, "before the second channel match");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(ChannelStatus) == TwoChannelFlags && ptu.ReadDoubleWord(Counter) == 6,
                "second channel matches at the sixth tick");
            RunFor(83);
            Expect(ptu.ReadDoubleWord(Counter), 6, "before continuous rollover");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter) == 0 && !ptu.Pulse.IsSet, "continuous rollover at MOD");
            RunFor(82);
            Expect(!ptu.Pulse.IsSet, "before the first tick after rollover");
            RunFor(1);
            Expect(ptu.Pulse.IsSet && ptu.ReadDoubleWord(Counter) == 1,
                "continuous rollover preserves the fractional clock phase");
        }

        private static void CheckBusClockDivision(IMachine machine)
        {
            const uint fastBusDividedBySeven = 0x00070601, fastBusDividedByFive = 0x00070401;
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            bus.WriteDoubleWord(ClockDividers, fastBusDividedBySeven);
            ptu.WriteDoubleWord(Modulo, 12);
            ptu.WriteDoubleWord(InterruptDelay, 6);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelDelay, 6);
            ptu.WriteDoubleWord(Control, StartSoftware | Continuous);
            RunFor(3499);
            Expect(ptu.ReadDoubleWord(Counter), 5, "a 12 MHz core and fast bus divider of seven leave the sixth tick pending at 3499 ns");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 6, "six counts at fast bus /7 take exactly 42 core cycles");
            Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag,
                "INTDLY and CHDLY match together at exactly 3500 ns");
            RunFor(1251);
            bus.WriteDoubleWord(PTU0Clock, 0);
            RunFor(10_000);
            Expect(ptu.ReadDoubleWord(Counter), 8, "the IPC gate pauses the partially completed divided tick");
            bus.WriteDoubleWord(PTU0Clock, Enable);
            RunFor(2248);
            Expect(ptu.ReadDoubleWord(Counter), 11, "continuous rollover is still pending at 6999 ns of active clock");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 0, "continuous rollover reaches MOD at exactly 7000 ns of active clock");

            ptu = ResetPTU0(machine);
            bus.WriteDoubleWord(ClockDividers, fastBusDividedBySeven);
            ptu.WriteDoubleWord(Prescaler, 1); // Ten fast bus pulses per count.
            ptu.WriteDoubleWord(Modulo, 3);
            ptu.WriteDoubleWord(InterruptDelay, 2);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelDelay, 1);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(3200); // Five complete fast bus pulses and part of the sixth pulse.
            bus.WriteDoubleWord(ClockDividers, fastBusDividedByFive);
            RunFor(2083);
            Expect(ptu.ReadDoubleWord(Counter), 0, "the remaining five prescaler pulses have not reached the threshold");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 1, "changing the fast bus divisor keeps the five completed prescaler pulses");
            Expect(ptu.ReadDoubleWord(ChannelStatus), Channel0Flag, "the first pretrigger uses the new fast bus divisor");
            RunFor(4165);
            Expect(!ptu.IRQ.IsSet, "the second count is still pending one ns before its exact deadline");
            RunFor(1);
            Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(Counter) == 2, "the second count arrives 6250 ns after the divisor change");
        }

        private static void CheckDeepSleepClock(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            const int lastChannel = 7;
            const uint channelFlag = 1u << (16 + lastChannel);
            var output = (GPIO)ptu.Connections[lastChannel];
            uint edges = 0;
            void Observe(bool value) { if(value) edges++; }
            output.AddStateChangedHook(Observe);
            try
            {
                Expect((uint)ptu.Connections.Count, 8, "the ME0 PTU exposes eight pretrigger channels");
                ptu.WriteDoubleWord(Modulo, 6);
                ptu.WriteDoubleWord(ChannelDelay + lastChannel * 4, 3);
                ptu.WriteDoubleWord(ChannelDelay + (lastChannel + 1) * 4, 5);
                ptu.WriteDoubleWord(ChannelControl, (1u << lastChannel) | (1u << (8 + lastChannel)));
                ptu.WriteDoubleWord(Control, StartSoftware);

                RunFor(191);
                Expect(ptu.ReadDoubleWord(Counter), 2, "the PTU runs with only CLKEN set in the IPC");
                Expect(ptu.ReadDoubleWord(ChannelDelay + (lastChannel + 1) * 4), 0, "CHDLY ends at channel 7");
                power.OnGPIO(0, true);
                Expect(clock.FastBusFrequency == 0 && clock.SourceFrequency(2) == 12_000_000,
                    "DeepSleep stops the fast bus while the SIRC stays available");
                RunFor(5_000);
                Expect(ptu.ReadDoubleWord(Counter), 2, "DeepSleep holds the in-flight counter");
                Expect(edges, 0, "the stopped fast bus prevents a pretrigger");

                power.OnGPIO(0, false);
                RunFor(58);
                Expect(ptu.ReadDoubleWord(ChannelStatus), 0, "the third tick is pending one ns before its resumed deadline");
                RunFor(1);
                Expect(ptu.ReadDoubleWord(ChannelStatus), channelFlag, "channel 7 matches at 250 ns of active bus clock");
                Expect(edges, 1, "only one channel 7 pretrigger reaches the output");
            }
            finally
            {
                power.OnGPIO(0, false);
                output.RemoveStateChangedHook(Observe);
            }
        }

        private static void CheckSoftwareTriggerLoad(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            const uint originalPulseDelay = (18u << 16) | 2u;
            const uint nextPulseDelay = (7u << 16) | 3u;
            ptu.WriteDoubleWord(Modulo, 20);
            ptu.WriteDoubleWord(InterruptDelay, 18);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelDelay, 8);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(PulseDelay, originalPulseDelay);
            ptu.WriteDoubleWord(PulseEnable, 1);
            ptu.WriteDoubleWord(Control, StartSoftware | Continuous);
            RunFor(251);
            ptu.WriteDoubleWord(Modulo, 12);
            ptu.WriteDoubleWord(InterruptDelay, 10);
            ptu.WriteDoubleWord(ChannelDelay, 6);
            ptu.WriteDoubleWord(PulseDelay, nextPulseDelay);
            var armed = Enable | Continuous | SoftwareSource | LoadAtTrigger;
            ptu.WriteDoubleWord(Control, armed | LoadPending);
            ptu.WriteDoubleWord(PulseDelay, 0);
            Expect(ptu.ReadDoubleWord(Control) == (armed | LoadPending)
                && ptu.ReadDoubleWord(Modulo) == 20 && ptu.ReadDoubleWord(ChannelDelay) == 8,
                "active values before software trigger load");
            Expect(ptu.Pulse.IsSet && ptu.ReadDoubleWord(PulseDelay) == originalPulseDelay,
                "arming the load retains the active pulse and its original delays");
            RunFor(149);
            ptu.WriteDoubleWord(Control, armed | SoftwareTrigger);
            Expect(ptu.ReadDoubleWord(Control) == armed && ptu.ReadDoubleWord(Modulo) == 12
                && ptu.ReadDoubleWord(InterruptDelay) == 10 && ptu.ReadDoubleWord(ChannelDelay) == 6,
                "a software trigger loads all pending values");
            Expect(ptu.Pulse.IsSet && ptu.ReadDoubleWord(PulseDelay) == nextPulseDelay,
                "the trigger activates the buffered pulse delays and discards the write made with LDOK set");
            Expect(ptu.ReadDoubleWord(Counter), 4, "software trigger load preserves the running counter");
            RunFor(99);
            Expect(ptu.ReadDoubleWord(Counter) == 5 && ptu.ReadDoubleWord(ChannelStatus) == 0,
                "before the new channel delay");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter) == 6 && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag,
                "new delay matches on the sixth original tick");
            RunFor(83);
            Expect(ptu.Pulse.IsSet, "pulse remains high one ns before the replacement falling compare");
            RunFor(1);
            Expect(!ptu.Pulse.IsSet, "the already-high pulse falls at the newly loaded tick seven");
            RunFor(249);
            Expect(!ptu.IRQ.IsSet, "before the new interrupt comparison");
            RunFor(1);
            Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(Counter) == 10, "new interrupt matches at the tenth original tick");
            RunFor(165);
            Expect(ptu.ReadDoubleWord(Counter), 11, "before new rollover");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 0, "new modulus takes effect in the running cycle");
            RunFor(249);
            Expect(!ptu.Pulse.IsSet, "pulse remains low before tick three of the next cycle");
            RunFor(1);
            Expect(ptu.Pulse.IsSet, "the next cycle uses the newly loaded rising compare");
        }

        private static void CheckEitherLoadEvent(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            ptu.WriteDoubleWord(Modulo, 12);
            ptu.WriteDoubleWord(Control, StartSoftware | Continuous);
            var either = Enable | Continuous | SoftwareSource | LoadAtRollover | LoadAtTrigger;
            RunFor(250);
            ptu.WriteDoubleWord(Modulo, 9);
            ptu.WriteDoubleWord(Control, either | LoadPending);
            ptu.WriteDoubleWord(Modulo, 1);
            ptu.WriteDoubleWord(Control, either);
            Expect(ptu.ReadDoubleWord(Control), either | LoadPending, "writing zero leaves LDOK pending");
            RunFor(749);
            Expect(ptu.ReadDoubleWord(Modulo), 12, "old modulus before rollover loads the buffer");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Control) == either && ptu.ReadDoubleWord(Modulo) == 9
                && ptu.ReadDoubleWord(Counter) == 0, "rollover loads the original buffered modulus despite a blocked write");
            ptu.WriteDoubleWord(Modulo, 6);
            ptu.WriteDoubleWord(Control, either | LoadPending);
            RunFor(250);
            ptu.WriteDoubleWord(Control, either | SoftwareTrigger);
            Expect(ptu.ReadDoubleWord(Control) == either && ptu.ReadDoubleWord(Modulo) == 6
                && ptu.ReadDoubleWord(Counter) == 3, "software trigger can win the other load race");
        }

        private static void CheckModulusLoadAfterCounterPassed(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            ptu.WriteDoubleWord(Modulo, 20);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelDelay, 8);
            ptu.WriteDoubleWord(InterruptDelay, 9);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(600);
            Expect(ptu.ReadDoubleWord(Counter), 7, "counter before loading a modulus it has already passed");
            ptu.WriteDoubleWord(Modulo, 4);
            ptu.WriteDoubleWord(Control, StartSoftware | LoadAtTrigger | LoadPending);
            Expect(ptu.ReadDoubleWord(Modulo), 4, "new modulus loads on a software trigger");
            RunFor(66);
            Expect(ptu.ReadDoubleWord(Counter) == 7 && ptu.ReadDoubleWord(ChannelStatus) == 0,
                "before tick eight with the modulus already behind CNT");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter) == 8 && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag,
                "channel comparison still executes past the new modulus");
            RunFor(83);
            Expect(ptu.IRQ.IsSet && ptu.ReadDoubleWord(Counter) == 9, "interrupt compares past the new modulus");
            ptu.WriteDoubleWord(Status, 1);
            RunFor(5_460_583);
            Expect(ptu.ReadDoubleWord(Counter), 0xffff, "last count before normal 16-bit overflow");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 0, "16-bit wrap returns CNT to zero");
            RunFor(332);
            Expect(ptu.ReadDoubleWord(Counter), 3, "one-shot runs until it matches the new modulus");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 0, "one-shot stops on the new modulus");
            RunFor(250);
            Expect(ptu.ReadDoubleWord(Counter), 0, "one-shot remains stopped after the modulus match");
        }

        private static void CheckPrescaler(IMachine machine)
        {
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            ptu.WriteDoubleWord(Prescaler, 0x1f);
            ptu.WriteDoubleWord(Modulo, 4);
            ptu.WriteDoubleWord(InterruptDelay, 3);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
            ptu.WriteDoubleWord(ChannelDelay, 1);
            ptu.WriteDoubleWord(ChannelDelay + 4, 2);
            ptu.WriteDoubleWord(PulseEnable, 1);
            ptu.WriteDoubleWord(PulseDelay, 0x20001);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(426_666);
            Expect(ptu.ReadDoubleWord(Counter) == 0 && ptu.ReadDoubleWord(ChannelStatus) == 0 && !ptu.Pulse.IsSet,
                "before 5120 source cycles");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter) == 1 && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag
                && ptu.Pulse.IsSet, "5120 source cycles end at 426667 ns");
            RunFor(173_334);
            bus.WriteDoubleWord(PTU0Clock, 0);
            RunFor(1_000_000);
            Expect(ptu.ReadDoubleWord(Counter) == 1 && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag
                && ptu.Pulse.IsSet, "clock gate preserves the first channel match");
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
            bus.WriteDoubleWord(PTU0Clock, Enable);
            RunFor(253_332);
            Expect(ptu.ReadDoubleWord(Counter) == 1 && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag
                && ptu.Pulse.IsSet, "gate and CHCTRL preserve the prescaler progress");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter) == 2 && ptu.ReadDoubleWord(ChannelStatus) == TwoChannelFlags
                && !ptu.Pulse.IsSet, "second channel and pulse match at 853334 ns of active clock");
            RunFor(426_665);
            Expect(ptu.ReadDoubleWord(Counter) == 2 && !ptu.IRQ.IsSet, "before third divided tick");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter) == 3 && ptu.IRQ.IsSet, "IRQ at 1280000 ns of active clock");
            ptu.WriteDoubleWord(Prescaler, 0x1b);
            RunFor(213_333);
            Expect(ptu.ReadDoubleWord(Counter), 3, "prescaler write retains the completed counts");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Counter), 0, "2560 source cycles end the period after the prescaler update");
        }

        private static void CheckDMARequest(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            const uint dmaEnable = 1u << 6;
            var control = Enable | Continuous | SoftwareSource | dmaEnable;
            ptu.WriteDoubleWord(Modulo, 8);
            ptu.WriteDoubleWord(ChannelDelay, 2);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(InterruptDelay, 4);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(Control, control | SoftwareTrigger);

            RunFor(167);
            Expect(ptu.ReadDoubleWord(ChannelStatus), Channel0Flag, "an ADC pretrigger latches its own flag");
            Expect(!ptu.DMARequest.IsSet && !ptu.IRQ.IsSet, "the pretrigger does not set the counter request");
            RunFor(166);
            Expect(!ptu.DMARequest.IsSet, "the DMA request remains low one ns before INTDLY");
            RunFor(1);
            Expect(ptu.ReadDoubleWord(Status), 1, "INTDLY sets IF in DMA mode");
            Expect(ptu.DMARequest.IsSet && !ptu.IRQ.IsSet, "DMAEN sends the pending event to DMA instead of the IRQ");

            ptu.WriteDoubleWord(Control, control & ~dmaEnable);
            Expect(!ptu.DMARequest.IsSet && ptu.IRQ.IsSet, "clearing DMAEN routes the same pending IF to the IRQ");
            ptu.WriteDoubleWord(InterruptEnable, 0);
            ptu.WriteDoubleWord(Control, control);
            Expect(ptu.DMARequest.IsSet && !ptu.IRQ.IsSet, "DMAEN can publish IF with the CPU interrupt masked");
            ptu.WriteDoubleWord(Status, 1);
            Expect(!ptu.DMARequest.IsSet, "W1C clears the DMA request");
            RunFor(665);
            Expect(!ptu.DMARequest.IsSet, "DMA stays low until INTDLY of the next period");
            RunFor(1);
            Expect(ptu.DMARequest.IsSet && !ptu.IRQ.IsSet, "continuous mode issues the next DMA request on INTDLY");
            ptu.Reset();
            Expect(!ptu.DMARequest.IsSet && !ptu.IRQ.IsSet, "reset releases the PTU request outputs");
        }

        private static void CheckDMARequestAfterIRQReconfiguration(IMachine machine)
        {
            const uint dmaEnable = 1 << 6, control = Enable | SoftwareSource;
            var ptu = ResetPTU0(machine);
            ptu.WriteDoubleWord(Modulo, 8);
            ptu.WriteDoubleWord(InterruptDelay, 2);
            ptu.WriteDoubleWord(InterruptEnable, 1);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(167);
            Expect(ptu.IRQ.IsSet && !ptu.DMARequest.IsSet, "pending IF initially drives only the IRQ");

            uint irqFalls = 0, dmaRises = 0;
            void DisableDMAOnIRQFall(bool high)
            {
                if(!high && ++irqFalls == 1)
                {
                    ptu.WriteDoubleWord(Control, control);
                }
            }

            void RecordDMARise(bool high)
            {
                if(high)
                {
                    dmaRises++;
                }
            }

            ptu.IRQ.AddStateChangedHook(DisableDMAOnIRQFall);
            ptu.DMARequest.AddStateChangedHook(RecordDMARise);
            try
            {
                ptu.WriteDoubleWord(Control, control | dmaEnable);
                Expect(irqFalls, 1, "enabling DMA lowers the IRQ and invokes the callback once");
                Expect(ptu.ReadDoubleWord(Control), control, "the IRQ callback restores CTRL with DMAEN clear");
                Expect(ptu.ReadDoubleWord(Status), 1, "the callback leaves IF pending");
                Expect(ptu.IRQ.IsSet, "the pending IF drives the IRQ after restoring CTRL");
                Expect(!ptu.DMARequest.IsSet, "the earlier CTRL write does not assert DMA after the IRQ callback clears DMAEN");
                Expect(dmaRises, 0, "the earlier CTRL write emits no transient DMA request");
            }
            finally
            {
                ptu.IRQ.RemoveStateChangedHook(DisableDMAOnIRQFall);
                ptu.DMARequest.RemoveStateChangedHook(RecordDMARise);
            }
        }

        private static void CheckSimultaneousCompareFlags(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            var firstPretrigger = (GPIO)ptu.Connections[0];
            uint flagsAtInterrupt = 0, flagsAtPretrigger = 0, statusAtPretrigger = 0;
            var countAtPretrigger = uint.MaxValue;
            void ObserveInterrupt(bool value)
            {
                if(value)
                {
                    flagsAtInterrupt = ptu.ReadDoubleWord(ChannelStatus);
                }
            }
            void ObservePretrigger(bool value)
            {
                if(value)
                {
                    flagsAtPretrigger = ptu.ReadDoubleWord(ChannelStatus);
                    statusAtPretrigger = ptu.ReadDoubleWord(Status);
                    countAtPretrigger = ptu.ReadDoubleWord(Counter);
                }
            }

            ptu.IRQ.AddStateChangedHook(ObserveInterrupt);
            firstPretrigger.AddStateChangedHook(ObservePretrigger);
            try
            {
                ptu.WriteDoubleWord(Modulo, 8);
                ptu.WriteDoubleWord(InterruptDelay, 2);
                ptu.WriteDoubleWord(InterruptEnable, 1);
                ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
                ptu.WriteDoubleWord(ChannelDelay, 2);
                ptu.WriteDoubleWord(ChannelDelay + 4, 2);
                ptu.WriteDoubleWord(Control, StartSoftware);

                RunFor(166);
                Expect(!ptu.IRQ.IsSet && ptu.ReadDoubleWord(ChannelStatus) == 0, "no compare flags before the shared tick");
                RunFor(1);
                Expect(flagsAtInterrupt, TwoChannelFlags, "both CHF bits are visible at the IRQ edge");
                Expect(flagsAtPretrigger, TwoChannelFlags, "both CHF bits are visible at the first ADC pretrigger");
                Expect(statusAtPretrigger, 1, "IF is visible at the first ADC pretrigger");
                Expect(countAtPretrigger, 2, "CNT reads the matching count at the ADC pretrigger");

                ResetPTU0(machine);
                ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
                ptu.WriteDoubleWord(Control, StartSoftware);
                Expect(countAtPretrigger, 0, "a zero-delay ADC pretrigger reads the initial count after a reset");
            }
            finally
            {
                ptu.IRQ.RemoveStateChangedHook(ObserveInterrupt);
                firstPretrigger.RemoveStateChangedHook(ObservePretrigger);
            }
        }

        private static void CheckResetDuringPretrigger(IMachine machine)
        {
            const uint softwareReset = 1 << 1;
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            var firstPretrigger = (GPIO)ptu.Connections[0];
            var secondPretrigger = (GPIO)ptu.Connections[1];
            uint firstEdges = 0, secondEdges = 0;
            void ResetOnFirstPretrigger(bool high)
            {
                if(high && ++firstEdges == 1)
                {
                    bus.WriteDoubleWord(PTU0Clock, Enable | softwareReset);
                }
            }
            void CountSecondPretriggers(bool high)
            {
                if(high)
                {
                    secondEdges++;
                }
            }

            firstPretrigger.AddStateChangedHook(ResetOnFirstPretrigger);
            secondPretrigger.AddStateChangedHook(CountSecondPretriggers);
            try
            {
                Start(firstDelay: 2, secondDelay: 2);
                RunFor(166);
                Expect(firstEdges + secondEdges, 0, "both pretriggers wait for the shared compare");
                RunFor(1);
                Expect(firstEdges, 1, "CH0 delivers its pretrigger that asserts the software reset");
                Expect(secondEdges, 0, "software reset cancels the old CH1 pretrigger");
                Expect(bus.ReadDoubleWord(PTU0Clock), Enable | softwareReset, "IPC holds PTU0 in reset");
                Expect((ptu.ReadDoubleWord(Control) | ptu.ReadDoubleWord(Counter) | ptu.ReadDoubleWord(ChannelStatus)) == 0,
                    "control, counter, and compare flags are cleared after reset");
                Expect(!firstPretrigger.IsSet && !secondPretrigger.IsSet, "reset leaves both pretrigger lines low");

                bus.WriteDoubleWord(PTU0Clock, Enable);
                Start(firstDelay: 3, secondDelay: 6);
                RunFor(249);
                Expect(firstEdges == 1 && secondEdges == 0, "rearmed pretriggers wait for the new compare values");
                RunFor(1);
                Expect(firstEdges == 2 && secondEdges == 0, "only rearmed CH0 fires at the first new compare");
                RunFor(249);
                Expect(secondEdges, 0, "rearmed CH1 waits until its compare");
                RunFor(1);
                Expect(secondEdges, 1, "rearmed CH1 delivers its new pretrigger at the compare");
                RunFor(1_000);
                Expect(firstEdges == 2 && secondEdges == 1, "the rearmed one-shot delivers each new pretrigger once");
            }
            finally
            {
                firstPretrigger.RemoveStateChangedHook(ResetOnFirstPretrigger);
                secondPretrigger.RemoveStateChangedHook(CountSecondPretriggers);
            }

            void Start(uint firstDelay, uint secondDelay)
            {
                ptu.WriteDoubleWord(Modulo, 8);
                ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
                ptu.WriteDoubleWord(ChannelDelay, firstDelay);
                ptu.WriteDoubleWord(ChannelDelay + 4, secondDelay);
                ptu.WriteDoubleWord(Control, StartSoftware);
            }
        }

        private static void CheckQueuedCompareAfterResetAndGate(IMachine machine)
        {
            const int clockIndex = 70;
            const uint originalCompare = 6, newCompare = 12, softwareReset = 1 << 1;
            const ulong originalDeadline = 500, newDelay = 1_000;
            var bus = machine.SystemBus;
            var boardPTU = ResetPTU0(machine);
            var ipc = (YuntuIPC)machine["sysbus.ipc"];
            // The reset and gate callback must be registered before the PTU compare at the same deadline.
            var accessTimer = new LimitTimer(machine.ClockSource, 12_000_000, boardPTU, "PTU reset and gate",
                limit: originalCompare, workMode: WorkMode.OneShot, eventEnabled: true);
            var ptu = new YuntuProgrammableTriggerUnit(machine, ipc, clockIndex);
            var firstPretrigger = (GPIO)ptu.Connections[0];
            var secondPretrigger = (GPIO)ptu.Connections[1];
            uint firstEdges = 0, secondEdges = 0;
            var rearmed = false;

            accessTimer.LimitReached += ResetRearmAndGate;
            firstPretrigger.AddStateChangedHook(CountFirst);
            secondPretrigger.AddStateChangedHook(CountSecond);
            try
            {
                Start(originalCompare);
                accessTimer.Enabled = true;
                RunFor(originalDeadline - 1);
                Expect(!rearmed, "reset waits until the original compare deadline");
                ExpectNoCompare(originalCompare - 1, "before the original compare deadline");

                RunFor(1);
                Expect(rearmed, "IPC reset, rearm, and clock gate occur at the original compare deadline");
                ExpectNoCompare(0, "the stale callback cannot execute a compare on the gated new run");
                RunFor(newDelay);
                ExpectNoCompare(0, "the new compare waits while the clock is gated");

                bus.WriteDoubleWord(PTU0Clock, Enable);
                RunFor(newDelay - 1);
                ExpectNoCompare(newCompare - 1, "the rearmed compares wait for their own clock cycles");
                RunFor(1);
                Expect(ptu.ReadDoubleWord(Counter), newCompare, "the rearmed PTU reaches the new compare count");
                Expect(ptu.ReadDoubleWord(ChannelStatus), TwoChannelFlags, "both new pretriggers latch their compare flags");
                Expect(ptu.ReadDoubleWord(Status) == 1 && ptu.IRQ.IsSet && firstEdges == 1 && secondEdges == 1,
                    "the rearmed PTU issues its IRQ and both pretriggers exactly once at the new deadline");
            }
            finally
            {
                accessTimer.Enabled = false;
                accessTimer.LimitReached -= ResetRearmAndGate;
                firstPretrigger.RemoveStateChangedHook(CountFirst);
                secondPretrigger.RemoveStateChangedHook(CountSecond);
                bus.WriteDoubleWord(PTU0Clock, Enable | softwareReset);
                bus.WriteDoubleWord(PTU0Clock, Enable);
            }

            void ResetRearmAndGate()
            {
                bus.WriteDoubleWord(PTU0Clock, Enable | softwareReset);
                bus.WriteDoubleWord(PTU0Clock, Enable);
                Start(newCompare);
                bus.WriteDoubleWord(PTU0Clock, 0);
                rearmed = true;
            }

            void Start(uint compare)
            {
                ptu.WriteDoubleWord(Modulo, compare + 2);
                ptu.WriteDoubleWord(InterruptDelay, compare);
                ptu.WriteDoubleWord(InterruptEnable, 1);
                ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
                ptu.WriteDoubleWord(ChannelDelay, compare);
                ptu.WriteDoubleWord(ChannelDelay + 4, compare);
                ptu.WriteDoubleWord(Control, StartSoftware);
            }

            void ExpectNoCompare(uint count, string description)
            {
                Expect(ptu.ReadDoubleWord(Counter), count, description);
                Expect(ptu.ReadDoubleWord(Status) == 0 && ptu.ReadDoubleWord(ChannelStatus) == 0
                    && !ptu.IRQ.IsSet && firstEdges == 0 && secondEdges == 0, description);
            }

            void CountFirst(bool level) { if(level) firstEdges++; }
            void CountSecond(bool level) { if(level) secondEdges++; }
        }

        private static void CheckDelayBypass(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            var bypassed = (GPIO)ptu.Connections[0];
            var delayed = (GPIO)ptu.Connections[1];
            uint bypassedEdges = 0, delayedEdges = 0;
            void CountBypassed(bool value) { if(value) bypassedEdges++; }
            void CountDelayed(bool value) { if(value) delayedEdges++; }
            bypassed.AddStateChangedHook(CountBypassed);
            delayed.AddStateChangedHook(CountDelayed);
            try
            {
                const uint bypassChannel0 = 1u << 0, delayChannel1 = 1u << 9;
                const uint enableChannel1 = 1u << 1;
                ptu.WriteDoubleWord(Modulo, 6);
                ptu.WriteDoubleWord(ChannelControl, bypassChannel0 | enableChannel1 | delayChannel1);
                ptu.WriteDoubleWord(ChannelDelay, 2);
                ptu.WriteDoubleWord(ChannelDelay + 4, 3);
                ptu.WriteDoubleWord(Control, StartSoftware | Continuous);
                Expect(bypassedEdges == 1 && delayedEdges == 0 && ptu.ReadDoubleWord(ChannelStatus) == 0,
                    "initial trigger bypasses channel 0 without posting its compare flag");

                RunFor(84);
                ptu.WriteDoubleWord(Control, StartSoftware | Continuous);
                Expect(bypassedEdges == 2 && ptu.ReadDoubleWord(Counter) == 1,
                    "a new input trigger bypasses the delay without restarting the running counter");

                RunFor(82);
                Expect(ptu.ReadDoubleWord(ChannelStatus), 0, "no compare flag before the bypassed channel's programmed tick");
                RunFor(1);
                Expect(bypassedEdges == 2 && ptu.ReadDoubleWord(ChannelStatus) == Channel0Flag,
                    "bypassed channel compares at its programmed tick without emitting another edge");
                RunFor(83);
                Expect(delayedEdges == 1 && ptu.ReadDoubleWord(ChannelStatus) == TwoChannelFlags,
                    "the delayed channel emits at its own compare while the bypassed channel stays quiet");

                ptu.WriteDoubleWord(ChannelStatus, TwoChannelFlags);
                RunFor(250);
                Expect(bypassedEdges == 2 && ptu.ReadDoubleWord(Counter) == 0 && ptu.ReadDoubleWord(ChannelStatus) == 0,
                    "continuous rollover produces no new bypass edge or compare flag");
                RunFor(250);
                Expect(bypassedEdges == 2 && delayedEdges == 2 && ptu.ReadDoubleWord(ChannelStatus) == TwoChannelFlags,
                    "both comparators run in the next period and only the delayed output repeats");
            }
            finally
            {
                bypassed.RemoveStateChangedHook(CountBypassed);
                delayed.RemoveStateChangedHook(CountDelayed);
            }
        }

        private static void CheckADCPretriggers(IMachine machine)
        {
            var bus = machine.SystemBus;
            var ptu0 = ResetPTU0(machine);
            var ptu1 = (YuntuProgrammableTriggerUnit)machine["sysbus.ptu1"];
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            bus.WriteDoubleWord(ADC0Clock, 0x201);
            bus.WriteDoubleWord(ADC1Clock, 0x201);
            bus.WriteDoubleWord(PTU1Clock, Enable);
            bus.WriteDoubleWord(TMUClock, 1);
            bus.WriteDoubleWord(TMUToPTU1, 36);
            adc0.SetSample(3, 0x789);
            adc0.SetSample(7, 0x456);
            adc1.SetSample(4, 0x345);
            ConfigureADC(machine, ADC0, 3, 0x1000800);
            bus.WriteByte(ADC0 + ADCChannel + 1, 7);
            ConfigureADC(machine, ADC1, 4, 0x800);

            ptu1.WriteDoubleWord(Modulo, 180);
            ptu1.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu1.WriteDoubleWord(ChannelDelay, 24);
            ptu1.WriteDoubleWord(Control, Enable);
            ptu0.WriteDoubleWord(Prescaler, 1);
            ptu0.WriteDoubleWord(InterruptEnable, 1);
            ptu0.WriteDoubleWord(Modulo, 24);
            ptu0.WriteDoubleWord(InterruptDelay, 15);
            ptu0.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
            ptu0.WriteDoubleWord(ChannelDelay, 6);
            ptu0.WriteDoubleWord(ChannelDelay + 4, 12);
            ptu0.WriteDoubleWord(PulseEnable, 1);
            ptu0.WriteDoubleWord(PulseDelay, 0x90003);
            Expect(ptu0.ReadDoubleWord(Modulo) == 0xffff && ptu0.ReadDoubleWord(ChannelDelay) == 0,
                "buffer writes leave effective values intact");
            ptu0.WriteDoubleWord(Control, Enable | SoftwareSource);
            Expect(ptu0.ReadDoubleWord(Control) == (Enable | SoftwareSource)
                && ptu0.ReadDoubleWord(Modulo) == 24 && ptu0.ReadDoubleWord(ChannelDelay) == 6,
                "enabling loads the buffer in immediate mode");
            RunFor(10_000);
            Expect(ptu0.ReadDoubleWord(Counter) == 0 && ptu1.ReadDoubleWord(Counter) == 0
                && (bus.ReadDoubleWord(ADC0) & 0x49) == 0x41, "PTUs and ADC0 wait for a trigger");
            ptu0.WriteDoubleWord(Control, StartSoftware);
            RunFor(4_900);
            Expect(ptu0.Pulse.IsSet && ptu0.ReadDoubleWord(Counter) == 5 && ptu0.ReadDoubleWord(ChannelStatus) == 0
                && ptu1.ReadDoubleWord(ChannelStatus) == Channel0Flag, "PTU0 pulse triggers PTU1 through TMU");
            RunFor(1_800);
            Expect(ptu0.ReadDoubleWord(ChannelStatus) == Channel0Flag && (bus.ReadDoubleWord(ADC0) & 0x48) == 0
                && bus.ReadDoubleWord(ADC0 + 8) == 5 && bus.ReadDoubleWord(ADC0 + ADCData) == 0x30789,
                "PTU0 channel 0 only converts ADC0 sequence slot 0");
            Expect((bus.ReadDoubleWord(ADC1) & 8) != 0 && bus.ReadDoubleWord(ADC1 + ADCData) == 0x40345,
                "PTU1 converts ADC1 through the external trigger chain");
            RunFor(5_000);
            Expect(!ptu0.Pulse.IsSet && ptu0.ReadDoubleWord(ChannelStatus) == TwoChannelFlags
                && (bus.ReadDoubleWord(ADC0) & 8) != 0 && bus.ReadDoubleWord(ADC0 + 8) == 1
                && bus.ReadDoubleWord(ADC0 + ADCData) == 0x70456 && !ptu0.IRQ.IsSet,
                "second pretrigger finishes the ADC0 sequence before the PTU0 IRQ");
            RunFor(1_000);
            Expect(ptu0.IRQ.IsSet && ptu0.ReadDoubleWord(Status) == 1, "PTU0 signals IRQ at INTDLY");
        }

        private static void ConfigureADC(IMachine machine, ulong address, byte channel, uint config)
        {
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(address + 0x10, 12);
            bus.WriteByte(address + ADCChannel, channel);
            bus.WriteDoubleWord(address + 0x0c, config);
            bus.WriteDoubleWord(address + 8, 5);
        }

        private static void CheckOverlappingADCPretriggers(IMachine machine)
        {
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint armed = 5, enabled = 1;
            const uint endOfSequence = 8, overrun = 0x10, empty = 0x40;
            const uint resultFlags = endOfSequence | overrun | empty;

            bus.WriteDoubleWord(ADC0Clock, 0x203);
            bus.WriteDoubleWord(ADC0Clock, 0x201);
            bus.WriteDoubleWord(ADC0 + 0x10, 12);
            bus.WriteDoubleWord(ADC0 + 0x0c, 0x1000800);
            bus.WriteDoubleWord(ADC0 + ADCChannel, 0x0703);
            adc.SetSample(3, 0x789);
            adc.SetSample(7, 0x456);
            bus.WriteDoubleWord(ADC0 + 8, armed);
            RunFor(2_000);

            ptu.WriteDoubleWord(Modulo, 36);
            ptu.WriteDoubleWord(ChannelControl, TwoDelayedChannels);
            ptu.WriteDoubleWord(ChannelDelay, 12);
            ptu.WriteDoubleWord(ChannelDelay + 4, 18);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(1_500);
            Expect(ptu.ReadDoubleWord(ChannelStatus), TwoChannelFlags, "both pretrigger compares occur while the first conversion is pending");
            Expect(bus.ReadDoubleWord(ADC0) & resultFlags, empty, "an overlapping pretrigger does not fill the FIFO or flag overrun");
            RunFor(2_500);
            Expect(bus.ReadDoubleWord(ADC0) & resultFlags, 0, "only the first ADC result is ready and the sequence remains incomplete");
            Expect(bus.ReadDoubleWord(ADC0 + ADCData), 0x30789, "the overlapping trigger preserves the first sample");
            Expect(bus.ReadDoubleWord(ADC0) & resultFlags, empty, "the overlapping pretrigger is not replayed after conversion");
            Expect(bus.ReadDoubleWord(ADC0 + 8), armed, "ADC remains armed for the missing slot");

            ptu.WriteDoubleWord(ChannelControl, 0x202);
            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(4_000);
            Expect(bus.ReadDoubleWord(ADC0) & resultFlags, endOfSequence, "a new pretrigger for the missing slot completes the sequence");
            Expect(bus.ReadDoubleWord(ADC0 + ADCData), 0x70456, "the recovered result belongs to the second slot");
            Expect(bus.ReadDoubleWord(ADC0 + 8), enabled, "ADC disarms after both slots complete");
        }

        private static void CheckOneShotPulseLevel(IMachine machine)
        {
            var ptu = ResetPTU0(machine);
            ptu.WriteDoubleWord(Modulo, 4);
            ptu.WriteDoubleWord(PulseDelay, (6u << 16) | 2);
            ptu.WriteDoubleWord(PulseEnable, 1);
            ptu.WriteDoubleWord(Control, StartSoftware);

            RunFor(166);
            Expect(!ptu.Pulse.IsSet, "pulse remains low before its rising compare");
            RunFor(1);
            Expect(ptu.Pulse.IsSet, "pulse rises at the second count");
            RunFor(167);
            Expect(ptu.ReadDoubleWord(Counter) == 0 && ptu.Pulse.IsSet,
                "one-shot completion stops the counter with the falling compare still unreached");
            RunFor(500);
            Expect(ptu.Pulse.IsSet, "the stopped counter preserves the pulse level between triggers");

            ptu.WriteDoubleWord(PulseDelay, (1u << 16) | 2);
            ptu.WriteDoubleWord(Control, StartSoftware | LoadPending);
            RunFor(83);
            Expect(ptu.Pulse.IsSet, "the next trigger preserves the level until its first compare");
            RunFor(1);
            Expect(!ptu.Pulse.IsSet, "the low compare of the new cycle ends the pulse");
            RunFor(83);
            Expect(ptu.Pulse.IsSet, "the high compare still sets the output later in that cycle");
            ptu.WriteDoubleWord(Control, 0);
            Expect(!ptu.Pulse.IsSet, "disabling the PTU lowers the output");
        }

        private static void CheckADCTriggeredDMA(IMachine machine)
        {
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint cimControl = 0x4007b000, tmuADC0Trigger = 0x4004800c, dmaClock = 0x4007d020;
            const uint dma = 0x40008000, descriptor = dma + 0x400, destination = 0x20000500;
            const uint adcDMARequest = 42, ptu0Channel0Source = 34;
            const uint adcHardwareTrigger = 1u << 11, adcDMAEnable = 1, ptuDMAEnable = 1u << 6;
            const uint untouched = 0xaaaaaaaa;

            bus.WriteDoubleWord(TMUClock, 1);
            bus.WriteDoubleWord(tmuADC0Trigger, ptu0Channel0Source);
            bus.WriteDoubleWord(cimControl, 1u << 16); // Select ADC0 trigger signals synchronized through the TMU.
            bus.WriteDoubleWord(ADC0Clock, 0x203);
            bus.WriteDoubleWord(ADC0Clock, 0x201);
            bus.WriteDoubleWord(ADC0 + 0x10, 12);
            bus.WriteDoubleWord(ADC0 + 0x0c, adcHardwareTrigger | adcDMAEnable);
            bus.WriteByte(ADC0 + ADCChannel, 3);
            adc.SetSample(3, 0x789);

            bus.WriteDoubleWord(dmaClock, 1);
            bus.WriteDoubleWord(destination, untouched);
            bus.WriteDoubleWord(dma + 0x40, adcDMARequest);
            bus.WriteDoubleWord(descriptor, (uint)(ADC0 + ADCData));
            bus.WriteDoubleWord(descriptor + 4, 0x02020000); // Word-sized FIFO read and SRAM write.
            bus.WriteDoubleWord(descriptor + 8, 4);
            bus.WriteDoubleWord(descriptor + 0x10, destination);
            bus.WriteDoubleWord(descriptor + 0x14, 0x10000);
            bus.WriteDoubleWord(descriptor + 0x1c, 0x10008);
            bus.WriteDoubleWord(dma + 0x18, 1);
            bus.WriteDoubleWord(ADC0 + 8, 5);
            RunFor(2_000);

            ptu.WriteDoubleWord(Modulo, 24);
            ptu.WriteDoubleWord(InterruptDelay, 2);
            ptu.WriteDoubleWord(ChannelDelay, 12);
            ptu.WriteDoubleWord(ChannelControl, OneDelayedChannel);
            ptu.WriteDoubleWord(Control, StartSoftware | ptuDMAEnable);
            RunFor(167);
            Expect(ptu.DMARequest.IsSet, "the local PTU request asserts at INTDLY");
            Expect(bus.ReadDoubleWord(destination), untouched, "PTU INTDLY alone does not move data on DMA request 42");

            RunFor(834);
            Expect(ptu.ReadDoubleWord(ChannelStatus), Channel0Flag, "the later PTU compare triggers ADC0 through the TMU");
            Expect(bus.ReadDoubleWord(destination), untouched, "the DMA transfer waits for the ADC result");
            RunFor(5_000);
            Expect(bus.ReadDoubleWord(destination), 0x30789, "ADC0 DMA request moves the tagged result to SRAM");
            Expect(bus.ReadDoubleWord(ADC0) & 0x48, 0x48, "DMA empties the FIFO and leaves the sequence flag set");
            Expect(ptu.DMARequest.IsSet, "ADC DMA completion leaves the local PTU request pending");
            ptu.WriteDoubleWord(Status, 1);
            Expect(!ptu.DMARequest.IsSet, "clearing the PTU flag ends its request");
        }

        private static void CheckACMPWindowFromPulse(IMachine machine)
        {
            const ulong acmpControl = 0x40043000, acmpDac = acmpControl + 4;
            const ulong acmpStatus = acmpControl + 0x18, acmpInterruptEnable = acmpControl + 0x1c;
            const ulong acmpClock = 0x4007d10c, cimControl = 0x4007b000, tmuAcmpTrigger = 0x4004801c;
            const uint ptu0PulseSource = 36, acmpTriggerSelection = 3u << 8;
            const uint sircEnabled = 0x201, windowMode = 2u << 4, positiveInputPin = 1u << 8, bothEdges = 3u << 28;
            const uint output = 1, rising = 1u << 1, falling = 1u << 2;
            var bus = machine.SystemBus;
            var ptu = ResetPTU0(machine);
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
            var window = tmu.Connections[28];

            bus.WriteDoubleWord(acmpClock, sircEnabled | 2);
            bus.WriteDoubleWord(acmpClock, sircEnabled);
            bus.WriteDoubleWord(TMUClock, Enable);
            bus.WriteDoubleWord(cimControl, bus.ReadDoubleWord(cimControl) & ~acmpTriggerSelection);
            bus.WriteDoubleWord(tmuAcmpTrigger, ptu0PulseSource);
            bus.WriteDoubleWord(acmpDac, 0x8001);
            bus.WriteDoubleWord(acmpInterruptEnable, 1);
            comparator.SetSample(0, 0x900);
            bus.WriteDoubleWord(acmpControl, bothEdges | positiveInputPin | windowMode | Enable);
            ptu.WriteDoubleWord(Modulo, 9);
            ptu.WriteDoubleWord(PulseEnable, 1);
            ptu.WriteDoubleWord(PulseDelay, (6u << 16) | 2);
            ptu.WriteDoubleWord(Control, StartSoftware);

            RunFor(166);
            Expect(!ptu.Pulse.IsSet && !window.IsSet, "the ACMP window stays closed before the PTU rising compare");
            Expect(bus.ReadDoubleWord(acmpStatus), 0, "the closed ACMP window holds the low output despite a high input");
            RunFor(1);
            Expect(ptu.Pulse.IsSet && window.IsSet, "the PTU rising compare opens the ACMP window through the TMU");
            Expect(bus.ReadDoubleWord(acmpStatus), output | rising, "the open window samples the high input");
            Expect(comparator.IRQ.IsSet, "the sampled rising edge raises the ACMP IRQ");
            bus.WriteDoubleWord(acmpStatus, rising);
            comparator.SetSample(0, 0x700);
            Expect(bus.ReadDoubleWord(acmpStatus), falling, "the ACMP tracks a falling input while the window is open");
            bus.WriteDoubleWord(acmpStatus, falling);

            RunFor(332);
            Expect(window.IsSet, "the window stays open one ns before the PTU falling compare");
            RunFor(1);
            Expect(!ptu.Pulse.IsSet && !window.IsSet, "the PTU falling compare closes the ACMP window through the TMU");
            comparator.SetSample(0, 0x900);
            RunFor(500);
            Expect(bus.ReadDoubleWord(acmpStatus), 0, "the closed window retains the low result between pulses");
            Expect(!comparator.IRQ.IsSet, "a change outside the window has no ACMP edge interrupt");

            ptu.WriteDoubleWord(Control, StartSoftware);
            RunFor(167);
            Expect(window.IsSet, "a second PTU pulse reopens the same window");
            Expect(bus.ReadDoubleWord(acmpStatus), output | rising, "the reopened window samples the retained high input");
            Expect(comparator.IRQ.IsSet, "the reopened window produces a fresh ACMP IRQ");
        }

        private static YuntuProgrammableTriggerUnit ResetPTU0(IMachine machine)
        {
            machine.SystemBus.WriteDoubleWord(TMUToPTU0, 0);
            machine.SystemBus.WriteDoubleWord(PTU0Clock, 3);
            machine.SystemBus.WriteDoubleWord(ClockDividers, FastBus12MHz);
            machine.SystemBus.WriteDoubleWord(PTU0Clock, Enable);
            return (YuntuProgrammableTriggerUnit)machine["sysbus.ptu0"];
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Expect(uint actual, uint expected, string description)
        {
            if(actual != expected)
            {
                throw new RecoverableException($"PTU {description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException($"PTU {description}");
            }
        }

        private const ulong PTU0 = 0x40046000, PTU0Clock = 0x4007d118, PTU1Clock = 0x4007d11c, TMUClock = 0x4007d120;
        private const ulong ClockDividers = 0x4007c004;
        private const uint FastBus12MHz = 0x00010301;
        private const ulong TMUToPTU0 = 0x40048038, TMUToPTU1 = 0x4004803c;
        private const ulong ADC0 = 0x40040000, ADC1 = 0x40041000, ADC0Clock = 0x4007d100, ADC1Clock = 0x4007d104;
        private const ulong ADCChannel = 0x2c, ADCData = 0x4c;
        private const int Control = 0, Prescaler = 4, InterruptEnable = 8, Status = 0xc;
        private const int Modulo = 0x10, Counter = 0x14, InterruptDelay = 0x18;
        private const int ChannelControl = 0x20, ChannelStatus = 0x24, ChannelDelay = 0x28;
        private const int PulseEnable = 0x190, PulseDelay = 0x194;
        private const uint Channel0Flag = 0x10000, TwoChannelFlags = 0x30000;
        private const uint OneDelayedChannel = 0x101, TwoDelayedChannels = 0x303;
        private const uint Enable = 1, LoadPending = 2, LoadAtRollover = 4, LoadAtTrigger = 8, Continuous = 0x10;
        private const uint SoftwareSource = 0x20, SoftwareTrigger = 0x80, StartSoftware = Enable | SoftwareSource | SoftwareTrigger;
    }
}
