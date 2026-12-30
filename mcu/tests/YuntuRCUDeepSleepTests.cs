using System;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuRCUDeepSleepTests
    {
        public static void CheckYuntuRCUDeepSleepEntry(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            const uint watchdogService = 0x4006a000, watchdogControl = watchdogService + 4;
            const uint watchdogTimeout = watchdogService + 0xc, watchdogCount = watchdogService + 0x14;
            YuntuRCUTests.LoadResetHandler(machine);
            bus.WriteDoubleWord(RcuBase, 1); // Acknowledge POR_LVD before checking RESET_b.
            bus.WriteDoubleWord(RcuBase + 4, 0x27701); // 120 SIRC cycles, FLTSTEN clear.
            bus.WriteDoubleWord(watchdogService, 0xb631);
            bus.WriteDoubleWord(watchdogService, 0xc278);
            bus.WriteDoubleWord(watchdogTimeout, 1_200_000);
            bus.WriteDoubleWord(watchdogControl, 5); // Enable WDG0 with SIRC and set DSDIS.

            var resets = 0;
            var ready = false;
            bool CheckAcknowledge() => ready;
            void OnReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
            pcu.RegisterLowPowerParticipant(CheckAcknowledge);
            machine.MachineReset += OnReset;
            try
            {
                cpu.IsHalted = false;
                RunFor(80_000);
                Expect(nvic.InDeepSleep.IsSet && pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    $"guest WFI ({nvic.InDeepSleep.IsSet}) requests DeepSleep ({pcu.LowPowerRequested}) with the active bus clock ({scu.FastBusFrequency})");

                var countWhileWaiting = bus.ReadDoubleWord(watchdogCount);
                rcu.SetResetPin(false);
                RunFor(4000);
                Expect(bus.ReadDoubleWord(watchdogCount) < countWhileWaiting, "WDG0 counts while DeepSleep entry waits for a peripheral");
                Expect(cpu.Clocked && resets == 0, "active filter rejects a short pulse while entry is pending");
                rcu.SetResetPin(true);
                RunFor(20_000);
                Expect(cpu.Clocked && resets == 0, "returning high cancels the pending active filter candidate");

                rcu.SetResetPin(false);
                RunFor(4000);
                Expect(cpu.Clocked, "a new low pulse is still being filtered before the acknowledgement");
                ready = true;
                pcu.RecheckLowPower();
                Expect(scu.IsDeepSleep, "peripheral acknowledgement allows DeepSleep");
                var countAtEntry = bus.ReadDoubleWord(watchdogCount);
                RunFor(1000);
                Expect(bus.ReadDoubleWord(watchdogCount) == countAtEntry, "DSDIS pauses WDG0 after acknowledged DeepSleep entry");
                Expect(!cpu.Clocked && resets == 0, "FLTSTEN clear bypasses the pending filter after DeepSleep entry");
                rcu.SetResetPin(true);
                RunFor(4000);
                Expect(resets == 1, "unfiltered release executes one reset");
                Expect(bus.ReadDoubleWord(RcuBase) == 2, "unfiltered reset is attributed to RESET_b");
            }
            finally
            {
                pcu.UnregisterLowPowerParticipant(CheckAcknowledge);
                machine.MachineReset -= OnReset;
            }
            Console.WriteLine("RCU filter and WDG0 follow acknowledged power mode");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuGPIOWakeFromLowPower(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckGPIOWake(machine, standby: false);
            machine.Reset();
            CheckGPIOWake(machine, standby: true);
            machine.Reset();
            CheckGPIOWake(machine, standby: false, filtered: true);
            Console.WriteLine("GPIO IRQ63 resumes WFI in DeepSleep and Standby");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWFIRequestTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            const uint wfi = YuntuRCUTests.ResetCode + 6;
            YuntuRCUTests.LoadResetHandler(machine);

            var earlier = RequestDelay(20);
            machine.Reset();
            var later = RequestDelay(60);
            Expect(earlier == later && earlier < TimeInterval.FromMicroseconds(1u).Ticks,
                $"WFI must start the PCU request at retirement regardless of the next timer (delays {earlier} ns and {later} ns)");
            Console.WriteLine($"PCU receives WFI at the instruction deadline ({earlier} ns after issue)");
            Environment.ExitCode = 0;

            ulong RequestDelay(uint nextTimerMicroseconds)
            {
                pcu.LowPowerAcknowledgeTimeoutMicroseconds = 100;
                ulong? instructionAt = null, requestedAt = null;
                void TrackWFI(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    instructionAt = machine.ClockSource.CurrentValue.Ticks;
                }
                void TrackRequest()
                {
                    if(pcu.LowPowerRequested)
                    {
                        requestedAt = machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.AddHook(wfi, TrackWFI);
                pcu.LowPowerRequestChanged += TrackRequest;
                try
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(nextTimerMicroseconds), _ => { });
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(80_000);
                    Expect(instructionAt.HasValue && requestedAt >= instructionAt,
                        $"the guest WFI must reach the PCU (instruction {instructionAt}, request {requestedAt})");
                    return requestedAt.Value - instructionAt.Value;
                }
                finally
                {
                    cpu.IsHalted = true;
                    pcu.LowPowerRequestChanged -= TrackRequest;
                    cpu.RemoveHook(wfi, TrackWFI);
                }
            }
        }

        public static void CheckYuntuLowPowerTimeoutRearm(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint timeoutMicroseconds = 100, lpack = 1u << 19;
            var timeout = TimeInterval.FromMicroseconds(timeoutMicroseconds).Ticks;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            // Register the new request first so the original expiry is queued when it runs.
            var rearm = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, rcu, "PCU request replacement",
                limit: timeout, workMode: WorkMode.OneShot, eventEnabled: true);
            using var pcu = new YuntuPowerController(machine, nvic, rcu, scu);
            var resets = 0;
            ulong? rearmedAt = null;
            bool Acknowledged() => false;
            void ReplaceRequest()
            {
                rearmedAt = machine.ClockSource.CurrentValue.Ticks;
                pcu.OnGPIO(0, false);
                pcu.OnGPIO(0, true);
            }
            void RearmAtExpiry(uint replacementTimeout)
            {
                var deadline = machine.ClockSource.CurrentValue.Ticks + timeout;
                pcu.LowPowerAcknowledgeTimeoutMicroseconds = timeoutMicroseconds;
                rearm.ResetValue();
                rearm.Enabled = true;
                pcu.OnGPIO(0, true);
                // The PCU samples the timeout setting when each request starts.
                pcu.LowPowerAcknowledgeTimeoutMicroseconds = replacementTimeout;
                RunFor(timeout);
                Expect(rearmedAt == deadline && pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    "a new DeepSleep request waits for acknowledgement at the original deadline");
            }
            void CountReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            cpu.IsHalted = true;
            machine.SystemBus.WriteDoubleWord(RcuBase, 1);
            pcu.RegisterLowPowerParticipant(Acknowledged);
            rearm.LimitReached += ReplaceRequest;
            machine.MachineReset += CountReset;
            try
            {
                RearmAtExpiry(0);
                RunFor(2 * timeout);
                Expect(resets == 0 && pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    "a replacement with no timeout keeps waiting after the queued old expiry");
                pcu.OnGPIO(0, false);

                RearmAtExpiry(timeoutMicroseconds);
                RunFor(timeout - 1);
                Expect(resets == 0 && pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    "the queued old expiry cannot reset the core before the replacement deadline");
                RunFor(1);
                RunFor(1_000);
                Expect(resets == 1 && machine.SystemBus.ReadDoubleWord(RcuBase) == lpack,
                    "the replacement deadline produces one LPACK reset");
                RunFor(timeout);
                Expect(resets == 1, "the replaced acknowledgement timer never resets the core again");
            }
            finally
            {
                machine.MachineReset -= CountReset;
                rearm.Enabled = false;
                rearm.LimitReached -= ReplaceRequest;
                pcu.OnGPIO(0, false);
                pcu.UnregisterLowPowerParticipant(Acknowledged);
            }
            Console.WriteLine("PCU acknowledgement timeout rearm checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerAcknowledgeTimeout(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            const uint vectors = 0x20000000, entry = 0x20000400, completed = 0x20000500;
            const uint pcuControl = 0x4007e00c, interruptPendingClear = 0xe000e280;
            const uint deepSleep = 0, standby = 3, powerDown = 1, lpack = 1u << 19;
            const uint timeoutMicroseconds = 100;
            const int wakeIRQ = 17;

            bus.WriteDoubleWord(RcuBase, 1);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
wfi
ldr r0, ={completed}
movs r1, #1
str r1, [r0]
after_wake:
nop
b.n after_wake
");
            bus.WriteDoubleWord(0xe000e100, 1u << wakeIRQ);
            pcu.LowPowerAcknowledgeTimeoutMicroseconds = timeoutMicroseconds;
            var peripheralReady = false;
            var resets = 0;
            ulong requestedAt = 0;
            bool Acknowledged() => peripheralReady;
            pcu.RegisterLowPowerParticipant(Acknowledged);
            pcu.LowPowerRequestChanged += TrackRequest;
            machine.MachineReset += CountReset;
            try
            {
                cpu.IsHalted = false;
                Request(deepSleep);
                peripheralReady = true;
                pcu.RecheckLowPower();
                Expect(scu.IsDeepSleep, "acknowledgement admits DeepSleep");
                RunFor(150_000);
                Expect(resets == 0 && scu.IsDeepSleep, "a completed entry cancels its timeout");
                Wake();

                Request(deepSleep);
                var originalRequest = requestedAt;
                bus.WriteDoubleWord(pcuControl, standby);
                Expect(pcu.RequestedMode == YuntuPowerMode.Standby && requestedAt > originalRequest && scu.FastBusFrequency != 0,
                    "changing a pending request notifies participants of the new mode before the clocks change");
                RunFor(originalRequest + TimeInterval.FromMicroseconds(timeoutMicroseconds).Ticks - machine.ClockSource.CurrentValue.Ticks);
                Expect(resets == 0 && pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    "the old deadline does not reset a retargeted request");
                RunToLastNanosecond();
                Wake();
                RunFor(150_000);
                Expect(resets == 0 && !pcu.LowPowerRequested, "an interrupt aborts the pending entry and cancels its timeout");

                const uint regfile = 0x40061000, marker = 0x137c259f;
                bus.WriteDoubleWord(regfile, marker);
                Request(powerDown);
                RunToLastNanosecond();
                Expect(resets == 0 && !pcu.IsPowerDown && scu.FastBusFrequency != 0,
                    "PowerDown is still pending one nanosecond before the deadline");
                RunFor(1);
                RunFor(1_000);
                Expect(resets == 1 && bus.ReadDoubleWord(RcuBase) == lpack,
                    "the missing acknowledgement raises one LPACK reset");
                Expect(rcu.WasInternalReset && !rcu.WasPowerDownWake && bus.ReadDoubleWord(regfile) == marker,
                    "LPACK is a warm reset and retains REGFILE");
                RunFor(150_000);
                Expect(resets == 1, "the previous entry timer does not survive the reset");
            }
            finally
            {
                cpu.IsHalted = true;
                pcu.UnregisterLowPowerParticipant(Acknowledged);
                pcu.LowPowerRequestChanged -= TrackRequest;
                machine.MachineReset -= CountReset;
            }
            Console.WriteLine("PCU acknowledgement timeout and cancellation checks passed");
            Environment.ExitCode = 0;

            void Request(uint mode)
            {
                peripheralReady = false;
                bus.WriteDoubleWord(completed, 0);
                bus.WriteDoubleWord(pcuControl, mode);
                cpu.PC = entry | 1;
                machine.ScheduleAction(TimeInterval.FromMicroseconds(5u), _ => { });
                RunFor(20_000);
                Expect(pcu.LowPowerRequested && nvic.InDeepSleep.IsSet && scu.FastBusFrequency != 0,
                    "WFI requests low power and the bus remains clocked while acknowledgement is pending");
            }

            void Wake()
            {
                nvic.OnGPIO(wakeIRQ, true);
                nvic.OnGPIO(wakeIRQ, false);
                RunFor(20_000);
                Expect(bus.ReadDoubleWord(completed) == 1 && !pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    "an eligible interrupt wakes WFI without taking its handler with PRIMASK set");
                bus.WriteDoubleWord(interruptPendingClear, 1u << wakeIRQ);
            }

            void RunToLastNanosecond()
            {
                var deadline = requestedAt + TimeInterval.FromMicroseconds(timeoutMicroseconds).Ticks;
                RunFor(deadline - machine.ClockSource.CurrentValue.Ticks - 1);
            }

            void TrackRequest()
            {
                if(pcu.LowPowerRequested)
                {
                    requestedAt = machine.ClockSource.CurrentValue.Ticks;
                }
            }

            void CountReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }
        }

        public static void CheckYuntuPowerDownEntryIRQ(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            const uint vectors = 0x20000000, entry = 0x20000400, irqHandler = 0x20000500, result = 0x20000600;
            const uint outerRam = 0x1fffbffc, ramMarker = 0x64d825f1;
            const int interrupt = 17;
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + (16 + interrupt) * sizeof(uint), irqHandler | 1);
            cpu.VectorTableOffset = vectors;
            // Portable TLib treats a branch to itself as WFI. Keep this terminal loop awake.
            cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
wfi
ldr r0, ={result}
movs r1, #1
str r1, [r0]
cpsie i
after_wake:
nop
b.n after_wake
");
            cpu.AssembleBlock(irqHandler, $@"
ldr r0, ={result}
mrs r1, ipsr
str r1, [r0, #4]
ldr r1, [r0]
str r1, [r0, #8]
bx lr
");
            bus.WriteDoubleWord(outerRam, ramMarker);
            bus.WriteDoubleWord(0x4007e00c, 1);
            bus.WriteDoubleWord(0xe000e100, 1u << interrupt);

            var ready = false;
            bool Acknowledged() => ready;
            pcu.RegisterLowPowerParticipant(Acknowledged);
            try
            {
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                cpu.IsHalted = false;
                RunFor(80_000);
                Expect(nvic.InDeepSleep.IsSet && pcu.LowPowerRequested && scu.FastBusFrequency != 0,
                    "PowerDown is pending while the peripheral is busy");
                nvic.OnGPIO(interrupt, true);
                nvic.OnGPIO(interrupt, false);
                Expect(nvic.MaskedInterruptPresent && !nvic.IRQ.IsSet,
                    "IRQ17 can wake WFI even while PRIMASK masks exception entry");
                ready = true;
                pcu.RecheckLowPower();
                Expect(!pcu.IsPowerDown && scu.FastBusFrequency != 0 && bus.ReadDoubleWord(outerRam) == ramMarker,
                    "a wake already pending at the final acknowledgement prevents PowerDown and SRAM loss");
                RunFor(20_000);
                Expect(!pcu.LowPowerRequested, "the CPU stays awake after IRQ17 releases WFI");
                Expect(bus.ReadDoubleWord(result) == 1, "the CPU continues past WFI under PRIMASK");
                Expect(bus.ReadDoubleWord(result + 4) == 16 + interrupt, "clearing PRIMASK admits IRQ17");
                Expect(bus.ReadDoubleWord(result + 8) == 1, "IRQ17 observes the write before PRIMASK was cleared");

                ready = false;
                bus.WriteDoubleWord(0xe000e180, 1u << interrupt);
                cpu.PC = entry | 1;
                machine.ScheduleAction(TimeInterval.FromMicroseconds(5u), _ => { });
                RunFor(20_000);
                Expect(nvic.InDeepSleep.IsSet && pcu.LowPowerRequested, "the second WFI waits for the peripheral again");
                nvic.OnGPIO(interrupt, true);
                nvic.OnGPIO(interrupt, false);
                Expect((bus.ReadDoubleWord(0xe000e200) & (1u << interrupt)) != 0 && !nvic.MaskedInterruptPresent,
                    "a disabled interrupt is pending without being able to wake WFI");
                ready = true;
                pcu.RecheckLowPower();
                Expect(pcu.IsPowerDown && bus.ReadDoubleWord(outerRam) == 0,
                    "an interrupt disabled at the NVIC allows PowerDown after acknowledgement");
            }
            finally
            {
                pcu.UnregisterLowPowerParticipant(Acknowledged);
            }
            Console.WriteLine("WFI wake eligibility controls PowerDown at the final acknowledgement");
            Environment.ExitCode = 0;
        }

        private static void CheckGPIOWake(IMachine machine, bool standby, bool filtered = false)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioe"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var ipc = (YuntuIPC)machine["sysbus.ipc"];
            const uint gpioBase = 0x40011400, gpioMux = 0x40016000;
            const uint inputEnable = gpioBase + 0x18, flags = gpioBase + 0x1c, pinControl = gpioBase + 0x80;
            const int wakePin = 3, maskedPin = 4, wakeIRQ = 63, gpioClockIndex = 17;
            const uint pinBit = 1u << wakePin, fallingIRQ = 10, fourSamples = 0x03010000;
            const uint vectors = 0x20000000, resetHandler = 0x20000400, irqHandler = 0x20000500, result = 0x20000600;
            const uint sramPattern = 0x64d825f1;
            uint[] sramBoundaryWords = { 0x1fffbffc, 0x1fffc000, 0x20003ffc, 0x20004000 };
            var mode = standby ? "Standby" : filtered ? "DeepSleep with filter" : "DeepSleep";

            bus.WriteDoubleWord(0x4007e00c, standby ? 3u : 0u);
            bus.WriteDoubleWord(0x4007c014, filtered ? 3u : 1u); // Retain SIRC in DeepSleep for the filtered case.
            bus.WriteDoubleWord(0x4007d000 + gpioClockIndex * sizeof(uint), 0xb0201); // SIRC divided by 12.
            bus.WriteDoubleWord(gpioMux + wakePin * sizeof(uint), 0x700); // PE3 in its digital alternate function.
            bus.WriteDoubleWord(gpioMux + maskedPin * sizeof(uint), 0x500); // PE4 CAN0_RX.
            bus.WriteDoubleWord(inputEnable, pinBit);
            bus.WriteDoubleWord(pinControl + wakePin * sizeof(uint), fallingIRQ | (filtered ? fourSamples : 0));
            bus.WriteDoubleWord(pinControl + maskedPin * sizeof(uint), fallingIRQ);
            gpio.OnGPIO(wakePin, true);
            gpio.OnGPIO(maskedPin, true);
            Expect(ipc.FunctionalFrequency(gpioClockIndex) == 1_000_000, $"{mode}: GPIO filter clock runs at 1 MHz in Active");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, resetHandler | 1);
            bus.WriteDoubleWord(vectors + (16 + wakeIRQ) * sizeof(uint), irqHandler | 1);
            // Check both sides of each boundary of the two SRAM banks retained in PowerDown.
            var readSram = string.Concat(sramBoundaryWords.Select((address, index) =>
                $"ldr r1, =0x{address:x}\nldr r1, [r1]\nstr r1, [r0, #{(index + 3) * sizeof(uint)}]\n"));
            cpu.AssembleBlock(resetHandler, $@"
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
dsb sy
isb sy
wfi
ldr r0, ={result}
{readSram}movs r1, #1
str r1, [r0]
after_wake:
nop
b.n after_wake
");
            cpu.AssembleBlock(irqHandler, $@"
ldr r0, ={flags}
ldr r1, [r0]
ldr r2, ={result}
str r1, [r2, #4]
mrs r3, IPSR
str r3, [r2, #8]
str r1, [r0]
bx lr
");
            bus.WriteDoubleWord(result, 0);
            bus.WriteDoubleWord(result + 4, 0);
            bus.WriteDoubleWord(result + 8, 0);
            foreach(var address in sramBoundaryWords)
            {
                bus.WriteDoubleWord(address, sramPattern ^ address);
            }
            bus.WriteDoubleWord(0xe000e104, 1u << (wakeIRQ % 32));
            cpu.VectorTableOffset = vectors;
            var resets = 0;
            void CountReset(IMachine _) => resets++;
            machine.MachineReset += CountReset;
            try
            {
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                cpu.IsHalted = false;
                RunFor(80_000);
                Expect(nvic.InDeepSleep.IsSet && scu.IsInLowPowerMode && !scu.IsPowerDown && scu.IsDeepSleep != standby
                    && scu.FastBusFrequency == 0 && ipc.FunctionalFrequency(gpioClockIndex) == (filtered ? 1_000_000ul : 0),
                    $"{mode}: WFI stops the bus and applies SIRC retention to the GPIO filter clock");

                gpio.OnGPIO(maskedPin, false);
                RunFor(20_000);
                Expect(nvic.InDeepSleep.IsSet && !gpio.IRQ.IsSet && bus.ReadDoubleWord(flags) == 0,
                    $"{mode}: PIER masks the falling edge on PE4");

                gpio.OnGPIO(wakePin, false);
                if(filtered)
                {
                    RunFor(3000);
                    gpio.OnGPIO(wakePin, true);
                    RunFor(20_000);
                    Expect(nvic.InDeepSleep.IsSet && bus.ReadDoubleWord(flags) == 0,
                        "DeepSleep with filter: a three-microsecond pulse is rejected");
                    gpio.OnGPIO(wakePin, false);
                    RunFor(3999);
                    Expect(nvic.InDeepSleep.IsSet && bus.ReadDoubleWord(flags) == 0,
                        "DeepSleep with filter: the fourth sample is still pending");
                    RunFor(1);
                    Expect(gpio.IRQ.IsSet || bus.ReadDoubleWord(result + 4) == pinBit,
                        "DeepSleep with filter: the fourth sample raises IRQ63");
                }
                RunFor(20_000);
                Expect(!nvic.InDeepSleep.IsSet && scu.FastBusFrequency != 0 && resets == 0,
                    $"{mode}: GPIO wake resumes the active clocks without reset");
                Expect(bus.ReadDoubleWord(result + 4) == pinBit && bus.ReadDoubleWord(result + 8) == 16 + wakeIRQ,
                    $"{mode}: the IRQ63 handler reads only the PE3 falling-edge flag");
                Expect(bus.ReadDoubleWord(result) == 1 && bus.ReadDoubleWord(flags) == 0 && !gpio.IRQ.IsSet,
                    $"{mode}: clearing PIFR lowers IRQ63 and the original code continues after WFI");
                for(var index = 0; index < sramBoundaryWords.Length; index++)
                {
                    var address = sramBoundaryWords[index];
                    Expect(bus.ReadDoubleWord(result + ((uint)index + 3) * sizeof(uint)) == (sramPattern ^ address),
                        $"{mode}: the guest reads its original SRAM word at 0x{address:x} after WFI");
                }
            }
            finally
            {
                cpu.IsHalted = true;
                machine.MachineReset -= CountReset;
            }
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }

        private const uint RcuBase = 0x4007f000;
    }
}
