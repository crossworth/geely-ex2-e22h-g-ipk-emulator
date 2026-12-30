using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuETMRTests
    {
        public static void CheckYuntuETMRGuestGateFault(this IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const ulong modulus = EnhancedTimerBase + 0x34, faultStatus = 0xe000ed28;
            const uint newModulus = 119;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(EnhancedTimerClock, 0);
            Equal(0, bus.ReadDoubleWord(EnhancedTimerClock), "IPC74 gate starts closed");
            Equal(ushort.MaxValue, bus.ReadDoubleWord(modulus), "host reads the eTMR1.MOD reset value");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={modulus}
movs r1, #{newModulus}
str.n r1, [r0]
ldr r2, ={results}
ldr r3, ={EnhancedTimerClock}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{newModulus}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #16]
wfi
b .");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2]
str r1, [r0, #4]
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            RunFor(1_000_000);

            var ipsr = bus.ReadDoubleWord(results);
            var cfsr = bus.ReadDoubleWord(results + 4);
            var bfar = bus.ReadDoubleWord(results + 8);
            var beforeReopenedWrite = bus.ReadDoubleWord(results + 12);
            var afterReopenedWrite = bus.ReadDoubleWord(results + 16);
            Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == modulus,
                $"the closed-gate store raises a precise HardFault at eTMR1.MOD, observed IPSR=0x{ipsr:x}, " +
                $"CFSR=0x{cfsr:x}, BFAR=0x{bfar:x}, MOD after reopening=0x{beforeReopenedWrite:x}, " +
                $"MOD after second store=0x{afterReopenedWrite:x}, PC=0x{cpu.PC.RawValue:x}");
            Equal(ushort.MaxValue, beforeReopenedWrite, "the faulting store preserves eTMR1.MOD");
            Equal(1, bus.ReadDoubleWord(EnhancedTimerClock), "the guest reopens IPC74");
            Equal(newModulus, afterReopenedWrite, "the repeated guest store updates eTMR1.MOD");
            Console.WriteLine("eTMR1 guest access faults with IPC74 closed and succeeds after reopening");
        }

        public static void CheckYuntuETMRGuestCompareStatus(this IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20001000, results = 0x20002000;
            const ulong channel0Control = EnhancedTimerBase + 0x80, channel0Value0 = channel0Control + 4;
            const ulong channel0Value1 = channel0Control + 8;
            const uint firstCompare = 4, secondCompare = 32, compareMode = 2, channel0Flag = 1;
            const uint oneMHzCounter = 0x2f01; // Reset fast bus at 48 MHz, divided by 48.
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            Equal(48_000_000, ((YuntuSystemClock)machine["sysbus.scu"]).FastBusFrequency, "reset fast-bus frequency");
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 63);
            bus.WriteDoubleWord(channel0Value0, firstCompare);
            bus.WriteDoubleWord(channel0Value1, secondCompare);
            bus.WriteDoubleWord(channel0Control, compareMode);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(results, uint.MaxValue);
            bus.WriteDoubleWord(results + 4, uint.MaxValue);
            bus.WriteDoubleWord(results + 8, uint.MaxValue);
            bus.WriteDoubleWord(results + 12, uint.MaxValue);

            // The guest enables the timer, waits 6.4 us at 10 MIPS and samples STS before reading CNT.
            cpu.AssembleBlock(entry, $@"
ldr r0, ={EnhancedTimerBase + Control}
ldr r1, ={oneMHzCounter}
ldr r2, ={results}
ldr r3, ={EnhancedTimerBase}
ldr r4, ={EnhancedCounter}
str r1, [r0]
.rept 64
nop
.endr
ldr r1, [r3]
str r1, [r2]
ldr r1, [r4]
str r1, [r2, #4]
b after_branch
nop
after_branch:
ldr r1, [r3]
str r1, [r2, #8]
ldr r1, [r4]
str r1, [r2, #12]
wfi
b .");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            RunFor(100_000);

            var status = bus.ReadDoubleWord(results);
            var count = bus.ReadDoubleWord(results + 4);
            var statusAfterBranch = bus.ReadDoubleWord(results + 8);
            var countAfterBranch = bus.ReadDoubleWord(results + 12);
            var liveControl = bus.ReadDoubleWord(EnhancedTimerBase + Control);
            var liveCount = bus.ReadDoubleWord(EnhancedCounter);
            var liveStatus = bus.ReadDoubleWord(EnhancedTimerBase);
            var details = $"guest STS=0x{status:x}, CNT={count}; after branch STS=0x{statusAfterBranch:x}, CNT={countAfterBranch}; " +
                $"host CTRL=0x{liveControl:x}, STS=0x{liveStatus:x}, CNT={liveCount}; guest PC=0x{cpu.PC.RawValue:x}";
            Equal(oneMHzCounter, liveControl, $"the guest enabled the 1 MHz counter ({details})");
            Expect(status != uint.MaxValue && count != uint.MaxValue && statusAfterBranch != uint.MaxValue && countAfterBranch != uint.MaxValue,
                $"the guest must complete both observations ({details})");
            Expect(countAfterBranch >= firstCompare + 2 && countAfterBranch < secondCompare,
                $"the post-branch count verifies the comparison window ({details})");
            Equal(channel0Flag, status & channel0Flag, $"the first guest STS read already observes the compare flag ({details})");
            Expect(count >= firstCompare + 2 && count < secondCompare,
                $"the first guest CNT read observes the elapsed count ({details})");
            Console.WriteLine("eTMR guest STS reports an elapsed compare without a prior timer read");
        }

        public static void CheckYuntuETMRGuestStoreMultiple(this IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20001000, results = 0x20002000;
            const ulong controlAddress = EnhancedTimerBase + Control;
            const uint oneMHzCounter = 0x2f01, reloadAtModulus = 1u << 6, reloadFlag = 1u << 12;
            const uint modulus = 9, startLoad = reloadAtModulus | LoadReady;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];

            Equal(48_000_000, ((YuntuSystemClock)machine["sysbus.scu"]).FastBusFrequency, "reset fast-bus frequency");
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, modulus);
            bus.WriteDoubleWord(EnhancedTimerBase + 0x18, 4); // Route MOD matches to ExtTrigger.
            Equal(0, bus.ReadDoubleWord(controlAddress), "the eTMR1 counter is stopped before STMIA");
            Expect(!timer.ExtTrigger.IsSet, "the eTMR1 trigger starts low");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            for(var offset = 0u; offset < 16; offset += 4)
            {
                bus.WriteDoubleWord(results + offset, uint.MaxValue);
            }
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #0x{controlAddress & 0xffff:x}
movt r0, #0x{controlAddress >> 16:x}
movw r1, #0x{oneMHzCounter:x}
movs r2, #{startLoad}
movw r4, #0x{results & 0xffff:x}
movt r4, #0x{results >> 16:x}
.rept 100
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r4]
sub.w r5, r0, #4
ldr r5, [r5]
str r5, [r4, #4]
.rept 875
nop
.endr
str r1, [r4, #8]
.rept 39
nop
.endr
str r2, [r4, #12]
wfi
b .");

            var writes = new List<(long Offset, uint Value)>();
            var matches = new List<(ulong Time, uint Before, uint After)>();
            ulong? start = null;
            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }
            void RecordStart(ICpuSupportingGdb _, ulong address)
            {
                cpu.SyncTime();
                start = machine.ClockSource.CurrentValue.Ticks;
            }
            void RecordMatch(bool high)
            {
                if(high)
                {
                    matches.Add((machine.ClockSource.CurrentValue.Ticks,
                        bus.ReadDoubleWord(results + 8), bus.ReadDoubleWord(results + 12)));
                }
            }

            bus.SetHookBeforePeripheralWrite<uint>(timer, RecordWrite);
            timer.ExtTrigger.AddStateChangedHook(RecordMatch);
            cpu.AddHook(entry, RecordStart);
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            try
            {
                RunFor(11_000);
            }
            finally
            {
                cpu.IsHalted = true;
                cpu.RemoveHook(entry, RecordStart);
                timer.ExtTrigger.RemoveStateChangedHook(RecordMatch);
                bus.SetHookBeforePeripheralWrite<uint>(timer, null);
            }

            Expect(writes.Count == 2, $"STMIA dispatches two eTMR1 writes exactly once each, got {writes.Count}");
            Expect(writes[0] == (Control, oneMHzCounter) && writes[1] == (Sync, startLoad),
                $"STMIA writes CTRL before SYNC, got {writes[0]} and {writes[1]}");
            Equal(controlAddress + 8, bus.ReadDoubleWord(results), "the guest records STMIA writeback after both transfers");
            Equal(startLoad, bus.ReadDoubleWord(results + 4), "the guest sees LDOK armed before the first modulus match");
            Expect(start.HasValue && matches.Count == 1, $"the counter produces one MOD match, got {matches.Count}");
            var match = matches[0];
            var delay = match.Time - start.Value;
            Expect(delay >= TimeInterval.FromNanoseconds(10_070).Ticks && delay <= TimeInterval.FromNanoseconds(10_080).Ticks,
                $"the first MOD match follows the guest prefix and nine counter ticks, got {delay} ticks from CPU start");
            Equal(oneMHzCounter, match.Before, "the ordinary guest store before the MOD match is visible at the trigger");
            Equal(uint.MaxValue, match.After, "the ordinary guest store after the MOD match is still pending at the trigger");
            Equal(startLoad, bus.ReadDoubleWord(results + 12), "the guest resumes and performs the store after the trigger");
            Equal(reloadAtModulus, bus.ReadDoubleWord(EnhancedTimerBase + Sync), "the modulus match consumes LDOK");
            Equal(reloadFlag, bus.ReadDoubleWord(EnhancedTimerBase) & reloadFlag, "the modulus match latches RF");
            Console.WriteLine("eTMR guest STMIA writes CTRL and SYNC once at the guest deadline");
        }

        public static void CheckYuntuETMRGuestShadowLoad(this IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20001000, results = 0x20002000;
            const ulong channel6Control = EnhancedTimerBase + 0x200, channel6Value0 = channel6Control + 4;
            const uint pwmWithChannelLoad = (1u << 28) | 1, reloadAtModulus = 1u << 6, reloadFlag = 1u << 12;
            const uint oneMHzCounter = 0x2f01; // Reset fast bus at 48 MHz, divided by 48.
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            Equal(48_000_000, ((YuntuSystemClock)machine["sysbus.scu"]).FastBusFrequency, "reset fast-bus frequency");
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 9);
            bus.WriteDoubleWord(channel6Control, pwmWithChannelLoad);
            bus.WriteDoubleWord(channel6Value0, 1);
            bus.WriteDoubleWord(channel6Control + 8, 8);
            bus.WriteDoubleWord(EnhancedTimerBase + Sync, reloadAtModulus);
            bus.WriteDoubleWord(EnhancedTimerBase + Control, oneMHzCounter);
            bus.WriteDoubleWord(channel6Value0, 5);
            Equal(1, bus.ReadDoubleWord(channel6Value0), "enabled PWM keeps the new compare value in its shadow register");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);

            // At 10 MIPS, the guest arms LDOK between the first MOD match and the first wrap.
            cpu.AssembleBlock(entry, $@"
ldr r0, ={EnhancedTimerBase + Sync}
ldr r1, ={channel6Value0}
ldr r2, ={results}
ldr r3, ={EnhancedCounter}
movs r4, #{reloadAtModulus | LoadReady}
.rept 90
nop
.endr
str r4, [r0]
ldr r5, [r3]
str r5, [r2]
ldr r5, [r1]
str r5, [r2, #4]
ldr r5, [r0]
str r5, [r2, #8]
.rept 120
nop
.endr
ldr r5, [r3]
str r5, [r2, #12]
ldr r5, [r1]
str r5, [r2, #16]
ldr r5, [r0]
str r5, [r2, #20]
ldr r0, ={EnhancedTimerBase}
ldr r5, [r0]
str r5, [r2, #24]
wfi
b .");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            RunFor(100_000);

            Equal(9, bus.ReadDoubleWord(results), "the first guest observation follows MOD and precedes the first wrap");
            Equal(1, bus.ReadDoubleWord(results + 4), "LDOK armed after MOD cannot load CH6_VAL0 in the previous period");
            Equal(LoadReady, bus.ReadDoubleWord(results + 8) & LoadReady, "LDOK stays pending until the next MOD match");
            var secondCount = bus.ReadDoubleWord(results + 12);
            Expect(secondCount is >= 1 and <= 4, $"the second guest observation follows the second wrap, CNT={secondCount}");
            Equal(5, bus.ReadDoubleWord(results + 16), "the next MOD match loads the buffered CH6_VAL0");
            Equal(0, bus.ReadDoubleWord(results + 20) & LoadReady, "the register load clears LDOK");
            Equal(reloadFlag, bus.ReadDoubleWord(results + 24) & reloadFlag, "the register load latches RF");
            Console.WriteLine("eTMR guest LDOK arms PWM shadow loading at the guest write time");
        }

        public static void CheckYuntuETMRGuestChannelMask(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            RunTrial(useBoundary: true);
            RunTrial(useBoundary: false);
            Console.WriteLine("eTMR1 CHMASK unmasks PA12 at the guest store and preserves its PWM compare deadline");

            void RunTrial(bool useBoundary)
            {
                const uint vectors = 0x20000000, entry = 0x20001000, stack = 0x20003000;
                const ulong maskAddress = EnhancedTimerBase + 0x28, channel6Control = EnhancedTimerBase + 0x200;
                const uint forceChannel6Low = 1u << 6, pwmMode = 1, alt2 = 2u << 8;
                const uint oneMHzCounter = 0x2f01, compare = 20, cpuMips = 10, instructionsBeforeWrite = 41;
                const ulong nanosecondsPerCounterTick = 1000;
                var lastPrefixInstruction = useBoundary ? "b.n unmask_pwm" : "nop";
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(EnhancedTimerClock, 3);
                bus.WriteDoubleWord(EnhancedTimerClock, 1);
                bus.WriteDoubleWord(PinMuxA12, alt2);
                bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 39);
                bus.WriteDoubleWord(channel6Control, pwmMode);
                bus.WriteDoubleWord(channel6Control + 8, compare);
                bus.WriteDoubleWord(maskAddress, forceChannel6Low);
                bus.WriteDoubleWord(EnhancedTimerBase + Control, oneMHzCounter);
                Expect(!portA.IsDrivingHigh(PWMPin), "CHMASK holds PA12 low during the initial PWM high interval");

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{maskAddress & 0xffff}
movt r0, #{maskAddress >> 16}
movs r1, #0
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
unmask_pwm:
str r1, [r0]
.rept 230
nop
.endr
wfi
b .");

                ulong? entryTime = null, firstHigh = null, firstLow = null;
                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordOutput(uint outputs)
                {
                    var now = machine.ClockSource.CurrentValue.Ticks;
                    if((outputs & (1u << PWMPin)) != 0) firstHigh ??= now;
                    else if(firstHigh.HasValue) firstLow ??= now;
                }

                cpu.AddHook(entry, RecordEntry);
                portA.OutputsChanged += RecordOutput;
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(25_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    portA.OutputsChanged -= RecordOutput;
                    cpu.RemoveHook(entry, RecordEntry);
                }

                var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                var highDelay = firstHigh - entryTime;
                Expect(highDelay == expectedDelay,
                    $"The CHMASK store unmasks PA12 at its instruction boundary, expected {expectedDelay} ns after entry, got {highDelay} ns");
                var compareDelay = firstLow - entryTime;
                Expect(compareDelay == compare * nanosecondsPerCounterTick,
                    $"PA12 returns low on the original PWM compare at 20000 ns, got {compareDelay} ns");
                Equal(0, bus.ReadDoubleWord(maskAddress), "The guest clears the effective output mask");
            }
        }

        public static void CheckYuntuETMROddOutputReadback(this IMachine machine)
        {
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            CheckOddOutputReadback((YuntuEnhancedTimer)machine["sysbus.etmr1"], affected: true);
            CheckOddOutputReadback((YuntuEnhancedTimer)machine["sysbus.etmrNominal"], affected: false);
            Console.WriteLine("E503002 mirrors eTMR output readback without changing pads or capture");
        }

        private static void CheckOddOutputReadback(YuntuEnhancedTimer timer, bool affected)
        {
            const int status = 0, ioStatus = 4, interruptEnable = 0x1c;
            const int channelInitial = 0x20, channelSoftwareValue = 0x24;
            const int channel0Control = 0x80, channel1Control = 0xc0, channel1CaptureValue = 0xd4;
            const int channelCount = 8, channelStride = 0x40;
            const uint even = 1, odd = 2, pair = even | odd;
            const uint evenChannels = 0x55, oddChannels = 0xaa;
            const uint softwarePwm = 0x201, compareWithOutputInit = 0x12, risingCapture = 0x01000003;
            var variant = affected ? "ME05 with E503002" : "nominal eTMR";

            void SetChannelModes(uint control)
            {
                for(var channel = 0; channel < channelCount; channel++)
                {
                    timer.WriteDoubleWord(channel0Control + channel * channelStride, control);
                }
            }

            void CheckOutputs(uint driven, uint aliased, string mode)
            {
                Equal(affected ? aliased : driven, timer.ReadDoubleWord(ioStatus) & byte.MaxValue, $"{variant} {mode} IOSTS");
                for(var channel = 0; channel < channelCount; channel++)
                {
                    Expect(timer.GetPadOutput(channel) == ((driven & (1u << channel)) != 0),
                        $"{variant} {mode} drives channel {channel} independently");
                }
            }

            timer.WriteDoubleWord(Control, Enable);
            SetChannelModes(softwarePwm);
            timer.WriteDoubleWord(channelSoftwareValue, evenChannels);
            CheckOutputs(evenChannels, byte.MaxValue, "PWM with even channels high");
            timer.WriteDoubleWord(channelSoftwareValue, oddChannels);
            CheckOutputs(oddChannels, 0, "PWM with odd channels high");

            timer.WriteDoubleWord(channelInitial, evenChannels);
            SetChannelModes(compareWithOutputInit);
            CheckOutputs(evenChannels, byte.MaxValue, "compare with even channels high");
            timer.WriteDoubleWord(channelInitial, oddChannels);
            SetChannelModes(compareWithOutputInit);
            CheckOutputs(oddChannels, 0, "compare with odd channels high");

            timer.WriteDoubleWord(channelInitial, even);
            timer.WriteDoubleWord(channel0Control, compareWithOutputInit);
            timer.WriteDoubleWord(channel1Control, risingCapture);
            timer.WriteDoubleWord(interruptEnable, odd);
            Equal(even, timer.ReadDoubleWord(ioStatus) & pair, $"{variant} low odd capture input reads low with even output high");
            Expect(!timer.GetPadOutput(1).HasValue && !timer.Connections[0].IsSet, $"{variant} capture starts idle");
            RunFor(1_000);
            timer.SetCaptureInput(1, true);
            Equal(pair, timer.ReadDoubleWord(ioStatus) & pair, $"{variant} high odd capture input reads high");
            Equal(timer.ReadDoubleWord(Counter), timer.ReadDoubleWord(channel1CaptureValue), $"{variant} odd channel captures CNT");
            Equal(odd, timer.ReadDoubleWord(status) & odd, $"{variant} odd capture sets CH1F");
            Expect(timer.Connections[0].IsSet, $"{variant} odd capture raises the paired interrupt");
        }

        public static void CheckYuntuETMRQuadratureOverflowDirection(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            const int Status = 0, QuadratureCount = 0xc, InterruptEnable = 0x1c;
            const int QuadratureControl = 0x40, QuadratureInitial = 0x44, QuadratureModulus = 0x48;
            const int PhaseA = 3, PhaseB = 2;
            const uint Overflow = 1u << 14, Down = 1u << 15;

            void PulseA()
            {
                gpiob.OnGPIO(PhaseA, true);
                gpiob.OnGPIO(PhaseA, false);
            }

            void Check(uint position, uint flags, string stage)
            {
                Equal(position, timer.ReadDoubleWord(QuadratureCount), stage + " count");
                Equal(flags, timer.ReadDoubleWord(Status) & (Overflow | Down), stage + " status");
                Expect(timer.IRQ.IsSet == ((flags & Overflow) != 0), stage + " IRQ");
            }

            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(0x4001300c, 0x400); // PB3: eTMR1 PHA.
            bus.WriteDoubleWord(0x40013008, 0x400); // PB2: eTMR1 PHB.
            gpiob.OnGPIO(PhaseB, true);
            timer.WriteDoubleWord(QuadratureInitial, 0);
            timer.WriteDoubleWord(QuadratureModulus, 2);
            timer.WriteDoubleWord(InterruptEnable, Overflow);
            timer.WriteDoubleWord(QuadratureControl, 1u | (2u << 4)); // Rising A counts in the direction selected by B.

            PulseA();
            PulseA();
            PulseA();
            Check(0, Overflow, "upward wrap");
            PulseA();
            gpiob.OnGPIO(PhaseB, false);
            PulseA();
            Check(0, Overflow, "downward step while the upward wrap is pending");
            timer.WriteDoubleWord(Status, Overflow);
            Check(0, Down, "W1C reveals the live downward direction");

            PulseA();
            Check(2, Overflow | Down, "downward wrap");
            PulseA();
            gpiob.OnGPIO(PhaseB, true);
            PulseA();
            Check(2, Overflow | Down, "upward step while the downward wrap is pending");
            timer.WriteDoubleWord(Status, Down);
            Check(2, Overflow | Down, "QDDIR is read-only");
            timer.WriteDoubleWord(Status, Overflow);
            Check(2, 0, "W1C reveals the live upward direction");
            Console.WriteLine("eTMR QDDIR preserves the pending quadrature overflow direction");
        }

        public static void CheckYuntuETMRRegisterFields(this IMachine machine)
        {
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            const ulong InterruptEnable = 0x1c, ChannelInitial = 0x20, ChannelSoftwareValue = 0x24, ChannelMask = 0x28;
            const ulong Channel0Control = 0x80, Channel7Control = 0x240;
            const uint DebugDisable = 1u << 15;

            void Check(ulong offset, uint value, uint expected, string description)
            {
                bus.WriteDoubleWord(EnhancedTimerBase + offset, value);
                Equal(expected, bus.ReadDoubleWord(EnhancedTimerBase + offset), description);
            }

            Check(Control, DebugDisable | ~0x8f0fff1fu, DebugDisable, "CTRL keeps DBGDIS and ignores reserved bits");
            Check(Sync, CounterInit | ~0x8f0ffff7u, CounterInit, "SYNC ignores reserved bits without issuing strobes");
            Check(InterruptEnable, uint.MaxValue, 0x61ff, "INTE exposes only implemented interrupt enables");
            Check(ChannelInitial, uint.MaxValue, byte.MaxValue, "CHINIT contains the eight channel initial levels");
            Check(ChannelSoftwareValue, uint.MaxValue, byte.MaxValue, "CHSWV contains the eight channel software levels");
            Check(ChannelMask, uint.MaxValue, 0xffff00ff, "CHMASK ignores the gap between mask enables and levels");
            Check(Channel0Control, uint.MaxValue, 0x53fff3e3, "channel control masks reserved bits and the write-only CHINIT strobe");
            Check(Channel7Control, uint.MaxValue, 0x53fff3e3, "the final channel uses the same control fields");
            Check(0x50, uint.MaxValue, 0, "the common register gap does not retain writes");
            Check(0xa8, uint.MaxValue, 0, "the gap between two channels does not retain writes");
            CheckPwmOutputInitialization(machine);
            CheckCapturePadPull(machine);
            CheckExternalClockPadPull(machine);
            Console.WriteLine("eTMR register access follows the ME0 device pack fields");
        }

        private static void CheckCapturePadPull(IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            const int pin = 2, status = 0, ioStatus = 4, interruptEnable = 0x1c, channelInitial = 0x20;
            const int channelControl = 0x80, captureValue = 0x94;
            const ulong pinMuxB2 = 0x40013008;
            const uint captureAlt = 0x200, pullDown = 2, pullUp = 3;
            const uint channel0 = 1, captureBothEdges = 0x03000003, captureFallingEdge = 0x02000003;
            const uint compareWithOutputInit = 2 | (1u << 4);

            void CheckInput(uint level, bool interrupt, string stage)
            {
                Equal(level, timer.ReadDoubleWord(ioStatus) & channel0, stage + " IOSTS.CH0IO");
                Equal(interrupt ? channel0 : 0, timer.ReadDoubleWord(status) & channel0, stage + " STS.CH0F");
                Expect(timer.Connections[0].IsSet == interrupt, stage + " capture IRQ");
            }

            void CheckCapture(uint level, string stage)
            {
                CheckInput(level, true, stage);
                Equal(timer.ReadDoubleWord(Counter), timer.ReadDoubleWord(captureValue), stage + " captured CNT");
                timer.WriteDoubleWord(status, channel0);
            }

            bus.WriteDoubleWord(EnhancedTimerClock, 3);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(pinMuxB2, captureAlt);
            timer.WriteDoubleWord(channelControl, captureBothEdges);
            timer.WriteDoubleWord(interruptEnable, channel0);
            timer.WriteDoubleWord(Control, Enable);
            CheckInput(0, false, "PB2 starts low with no pull or external drive");

            RunFor(1_000);
            bus.WriteDoubleWord(pinMuxB2, captureAlt | pullUp);
            CheckCapture(channel0, "enabling the pull-up on the active mux raises the capture input");

            RunFor(1_000);
            gpiob.OnGPIO(pin, false);
            CheckCapture(0, "external low overrides the pull-up");
            bus.WriteDoubleWord(pinMuxB2, captureAlt | pullDown);
            bus.WriteDoubleWord(pinMuxB2, captureAlt | pullUp);
            CheckInput(0, false, "changing the pull while actively driven low creates no capture");

            RunFor(1_000);
            gpiob.ReleaseExternalInput(pin);
            CheckCapture(channel0, "releasing the external drive restores the pulled-high input");

            RunFor(1_000);
            bus.WriteDoubleWord(pinMuxB2, captureAlt | pullDown);
            CheckCapture(0, "the pull-down takes an undriven capture input low");

            RunFor(1_000);
            gpiob.OnGPIO(pin, false);
            timer.WriteDoubleWord(channelInitial, channel0);
            timer.WriteDoubleWord(channelControl, compareWithOutputInit);
            Expect(gpiob.IsDrivingHigh(pin), "eTMR1 CH0 compare drives PB2 high");
            var previousCapture = timer.ReadDoubleWord(captureValue);

            timer.WriteDoubleWord(channelControl, captureFallingEdge);
            Expect(!gpiob.IsDrivingHigh(pin), "capture mode releases the compare output");
            CheckInput(0, false, "releasing the timer's own output establishes the external-low baseline");
            Equal(previousCapture, timer.ReadDoubleWord(captureValue), "changing modes preserves CVAL");

            gpiob.OnGPIO(pin, true);
            CheckInput(channel0, false, "falling-edge capture ignores the external rising edge");
            RunFor(1_000);
            gpiob.OnGPIO(pin, false);
            CheckCapture(0, "the next external falling edge captures CNT");
        }

        private static void CheckExternalClockPadPull(IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr2"];
            const int pin = 1;
            const uint gpioAlt = 0x100, clockAlt = 0x400, pullDown = 2, pullUp = 3;
            const uint externalClock = 1u << 4;

            bus.WriteDoubleWord(EnhancedTimerClock + 4, 1);
            timer.WriteDoubleWord(Control, Enable | externalClock);
            bus.WriteDoubleWord(PinMuxB1, clockAlt | pullUp);
            Equal(0, timer.ReadDoubleWord(Counter), "selecting PB1 ALT4 establishes the pulled-high TCLK baseline");

            bus.WriteDoubleWord(PinMuxB1, clockAlt | pullDown);
            Equal(0, timer.ReadDoubleWord(Counter), "the pulled-low transition does not increment CNT");
            bus.WriteDoubleWord(PinMuxB1, clockAlt | pullUp);
            Equal(1, timer.ReadDoubleWord(Counter), "changing the pull without remuxing produces a TCLK rising edge");

            gpiob.OnGPIO(pin, false);
            Equal(1, timer.ReadDoubleWord(Counter), "external low overrides the pull-up without incrementing CNT");
            gpiob.ReleaseExternalInput(pin);
            Equal(2, timer.ReadDoubleWord(Counter), "releasing external low produces a second TCLK rising edge");

            bus.WriteDoubleWord(PinMuxB1, gpioAlt | pullUp);
            gpiob.OnGPIO(pin, false);
            gpiob.ReleaseExternalInput(pin);
            Equal(2, timer.ReadDoubleWord(Counter), "the GPIO mux disconnects PB1 from TCLK");
        }

        private static void CheckPwmOutputInitialization(IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            const int IoStatus = 4, ChannelInitial = 0x20;
            const int Channel6Control = 0x200, Channel6Value0 = 0x204, Channel6Value1 = 0x208;
            const uint Channel6 = 1u << 6, PwmMode = 1, InitializeOutput = 1u << 4;

            void CheckOutput(bool high, string stage)
            {
                Expect(((timer.ReadDoubleWord(IoStatus) & Channel6) != 0) == high, stage + " IOSTS");
                Expect(gpioa.IsDrivingHigh(PWMPin) == high, stage + " PA12");
            }

            bus.WriteDoubleWord(EnhancedTimerClock, 3);
            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            timer.WriteDoubleWord(Modulo, 7);
            timer.WriteDoubleWord(Channel6Value0, 3);
            timer.WriteDoubleWord(Channel6Value1, 3);
            timer.WriteDoubleWord(Channel6Control, PwmMode);
            timer.WriteDoubleWord(Control, 0x7701); // 120 MHz / 120.
            timer.WriteDoubleWord(ChannelInitial, Channel6);
            CheckOutput(false, "writing CHINIT alone leaves active PWM low");
            timer.WriteDoubleWord(Channel6Control, PwmMode | InitializeOutput);
            Equal(PwmMode, timer.ReadDoubleWord(Channel6Control), "CHINIT strobe reads as zero");
            CheckOutput(true, "CHINIT strobe drives the saved value");
            timer.WriteDoubleWord(ChannelInitial, 0);
            RunFor(2999);
            CheckOutput(true, "latched high one ns before coincident VAL0 and VAL1");
            RunFor(1);
            CheckOutput(false, "coincident VAL0 and VAL1 resume ordinary PWM");

            timer.WriteDoubleWord(Channel6Value0, 0);
            timer.WriteDoubleWord(Channel6Value1, 0);
            timer.WriteDoubleWord(ChannelInitial, Channel6);
            timer.WriteDoubleWord(Channel6Control, PwmMode | InitializeOutput);
            RunFor(4999);
            CheckOutput(true, "latched high one ns before the match at INIT");
            RunFor(1);
            Equal(0, timer.ReadDoubleWord(Counter), "counter wraps to the matching initial value");
            CheckOutput(false, "match at INIT resumes ordinary PWM on the pad");
        }

        public static void CheckYuntuETMRPadModulation(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioc = (YuntuGPIO)machine["sysbus.gpioc"];
            var timer0 = (YuntuEnhancedTimer)machine["sysbus.etmr0"];
            var timer1 = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var timer2 = (YuntuEnhancedTimer)machine["sysbus.etmr2"];
            var timer3 = (YuntuEnhancedTimer)machine["sysbus.etmr3"];
            SetUpFastBus(bus);
            for(var index = 0; index < 4; index++)
            {
                bus.WriteDoubleWord(EnhancedTimerClock - 4 + (ulong)index * 4, 1);
            }
            bus.WriteDoubleWord(0x40014000, 0x200); // PC0: eTMR0 CH0.
            bus.WriteDoubleWord(0x40014004, 0x200); // PC1: eTMR0 CH1.
            bus.WriteDoubleWord(0x40012008, 0x200); // PA2: eTMR3 CH0.
            void PWM(YuntuEnhancedTimer timer, int channel, uint start, uint end)
            {
                var registers = 0x80 + channel * 0x40;
                timer.WriteDoubleWord(Modulo, 7);
                timer.WriteDoubleWord(registers, 1);
                timer.WriteDoubleWord(registers + 4, start);
                timer.WriteDoubleWord(registers + 8, end);
                timer.WriteDoubleWord(Control, 0x7701); // 120 MHz / 120.
            }
            void CheckPads(bool timer0Output, bool timer3Output, string stage)
            {
                Expect(gpioc.IsDrivingHigh(0) == timer0Output && gpioa.IsDrivingHigh(2) == timer3Output, stage);
            }
            PWM(timer0, 0, 0, 3);
            PWM(timer0, 1, 0, 8);
            PWM(timer3, 0, 0, 6);
            PWM(timer1, 0, 0, 8);
            PWM(timer1, 1, 2, 4);
            PWM(timer2, 0, 0, 8);
            PWM(timer2, 1, 1, 3);
            CheckPads(true, true, "both target outputs drive directly before modulation");
            const uint ModulateTimer0 = 1u << 16, ModulateTimer3 = 1u << 24;
            bus.WriteDoubleWord(CIMTimerOptions, ModulateTimer0 | ModulateTimer3);
            CheckPads(false, false, "both targets are gated by their initially low CH1 carrier");
            Expect(gpioc.IsDrivingHigh(1), "the unselected neighboring channel stays high");
            Equal(1, timer0.ReadDoubleWord(4) & 1, "CIM modulation leaves the timer's raw IOSTS high");
            RunFor(999);
            CheckPads(false, false, "before the first carrier transition");
            RunFor(1);
            CheckPads(false, true, "eTMR2_CH1 starts the eTMR3 output at 1000 ns");
            RunFor(999);
            CheckPads(false, true, "before the second carrier transition");
            RunFor(1);
            CheckPads(true, true, "eTMR1_CH1 starts the eTMR0 output at 2000 ns");
            RunFor(1000);
            CheckPads(false, false, "AND follows the earlier target or carrier fall");
            RunFor(5000);
            CheckPads(false, false, "both outputs remain gated at the start of the next period");
            bus.WriteDoubleWord(CIMTimerOptions, ModulateTimer3);
            CheckPads(true, false, "clearing one selector restores only that channel's direct output");
            RunFor(1000);
            CheckPads(true, true, "the unaffected carrier still advances without a pad selected");
            bus.WriteDoubleWord(0x40012008, 0x100);
            CheckPads(true, false, "remux releases the modulated pad");
            bus.WriteDoubleWord(0x40012008, 0x200);
            CheckPads(true, true, "reselecting the pad publishes the current modulated level");
            Console.WriteLine("CIM combines eTMR outputs with their internal CH1 carriers");
        }

        public static void CheckYuntuETMRModulusMatchReload(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            timer.WriteDoubleWord(Modulo, 5);
            timer.WriteDoubleWord(0x18, 4); // MOD match trigger.
            timer.WriteDoubleWord(0x1c, 1u << 13); // Overflow IRQ.
            timer.WriteDoubleWord(0x200, 1); // Channel 6 PWM.
            timer.WriteDoubleWord(0x208, 6);
            timer.WriteDoubleWord(Control, Enable);
            const uint LoadAtModulo = 0x4040; // REGLD=1, MASKLD=1.
            timer.WriteDoubleWord(Sync, LoadAtModulo);
            timer.WriteDoubleWord(Initial, 1);
            timer.WriteDoubleWord(Modulo, 9);
            timer.WriteDoubleWord(0x28, 1u << 6); // Mask channel 6 with a low level.
            timer.WriteDoubleWord(Sync, LoadAtModulo | LoadReady);

            RunFor(41);
            Equal(4, timer.ReadDoubleWord(Counter), "one ns before the old MOD match");
            Equal(5, timer.ReadDoubleWord(Modulo), "old MOD is visible before its match");
            Equal(LoadReady, timer.ReadDoubleWord(Sync) & LoadReady, "LDOK remains pending before the match");
            Expect(gpioa.IsDrivingHigh(PWMPin) && !timer.ExtTrigger.IsSet && !timer.IRQ.IsSet, "outputs before MOD match");
            RunFor(1);
            Equal(5, timer.ReadDoubleWord(Counter), "the old last count remains visible on the match tick");
            Equal(9, timer.ReadDoubleWord(Modulo), "the new MOD becomes visible at the old MOD match");
            Equal(1, timer.ReadDoubleWord(Initial), "the new INIT becomes visible at the old MOD match");
            Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, "MOD match consumes LDOK");
            Equal(0x1000, timer.ReadDoubleWord(0), "reload flag precedes overflow");
            Expect(!gpioa.IsDrivingHigh(PWMPin) && timer.ExtTrigger.IsSet && !timer.IRQ.IsSet, "mask and trigger apply on MOD match");
            timer.WriteDoubleWord(Modulo, 11);
            timer.WriteDoubleWord(Sync, LoadAtModulo | LoadReady);
            RunFor(7);
            Equal(5, timer.ReadDoubleWord(Counter), "the retiring period still holds its old last count");
            Expect(!timer.IRQ.IsSet, "no overflow before the following tick");
            RunFor(1);
            Equal(1, timer.ReadDoubleWord(Counter), "the retiring period wraps to the new INIT on the next tick");
            Equal(0x3000, timer.ReadDoubleWord(0), "both register reload and overflow are recorded");
            Expect(timer.IRQ.IsSet, "overflow reaches its IRQ on the wrap tick");
            Equal(LoadReady, timer.ReadDoubleWord(Sync) & LoadReady, "a newly armed load waits through the retiring wrap");
            RunFor(66);
            Equal(8, timer.ReadDoubleWord(Counter), "one ns before the next MOD match");
            Equal(9, timer.ReadDoubleWord(Modulo), "the next buffered MOD has not loaded yet");
            RunFor(1);
            Equal(11, timer.ReadDoubleWord(Modulo), "the next MOD match loads the new pending value");
            Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, "the next MOD match clears LDOK");

            const uint coincidentReload = (1u << 10) | (1u << 6); // CNTLD at MID, REGLD at MOD.
            const uint reloadFlag = 1u << 12;
            bus.WriteDoubleWord(EnhancedTimerClock, 3);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            timer.WriteDoubleWord(Midpoint, 5);
            timer.WriteDoubleWord(Modulo, 5);
            timer.WriteDoubleWord(Control, 0x7701); // 120 MHz / 120.
            timer.WriteDoubleWord(Sync, coincidentReload);
            timer.WriteDoubleWord(Modulo, 9);
            timer.WriteDoubleWord(Sync, coincidentReload | LoadReady);

            RunFor(4999);
            Equal(4, timer.ReadDoubleWord(Counter), "the counter is one ns before the coincident MID and MOD match");
            Equal(5, timer.ReadDoubleWord(Modulo), "the new MOD remains buffered before the coincident match");
            Equal(LoadReady, timer.ReadDoubleWord(Sync) & LoadReady, "the coincident match has not consumed LDOK");
            Equal(0, timer.ReadDoubleWord(0) & reloadFlag, "no register reload before the coincident match");
            RunFor(1);
            Equal(9, timer.ReadDoubleWord(Modulo), "the MOD match transfers the buffer even when MID reloads the counter");
            Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, "the coincident register load clears LDOK");
            Equal(reloadFlag, timer.ReadDoubleWord(0) & reloadFlag, "the coincident register load latches RF");
            Console.WriteLine("eTMR loads at MOD match and raises overflow on the following tick");
        }

        public static void CheckYuntuETMRLoadingFrequency(this IMachine machine)
        {
            const int status = 0, channelMask = 0x28, channel6 = 0x200, compare = 0x208;
            const uint externalClock = 1u << 4, channelLoad = 1u << 28, channel6Mask = 1u << 6;
            const uint loadAtModulo = 1u << 6, skipTwoMatches = 2u << 24, clearLoad = 1u << 1, reloaded = 1u << 12;
            var bus = machine.SystemBus;
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];

            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            bus.WriteDoubleWord(PinMuxB1, 0x400);
            timer.WriteDoubleWord(Modulo, 3);
            timer.WriteDoubleWord(channel6, channelLoad | 1);
            timer.WriteDoubleWord(compare, 4);
            timer.WriteDoubleWord(Control, Enable | externalClock);
            timer.WriteDoubleWord(Sync, loadAtModulo | skipTwoMatches);
            timer.WriteDoubleWord(Modulo, 5);
            timer.WriteDoubleWord(compare, 2);
            timer.WriteDoubleWord(channelMask, channel6Mask);
            timer.WriteDoubleWord(Sync, loadAtModulo | skipTwoMatches | LoadReady);

            Pulse(3);
            CheckPending(3, "first MOD match");
            Pulse(4);
            CheckPending(3, "second MOD match");
            Pulse(3);
            CheckPending(2, "one input edge before the third MOD match");
            Pulse(1);
            Equal(3, timer.ReadDoubleWord(Counter), "the third match still exposes the old last count");
            Equal(5, timer.ReadDoubleWord(Modulo), "the third MOD match commits the buffered modulus");
            Equal(2, timer.ReadDoubleWord(compare), "the third MOD match commits the buffered compare");
            Equal(channel6Mask, timer.ReadDoubleWord(channelMask), "the third MOD match commits the buffered mask");
            Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, "successful load clears LDOK");
            Equal(reloaded, timer.ReadDoubleWord(status) & reloaded, "successful load sets RF");
            Expect(!portA.IsDrivingHigh(PWMPin), "the loaded mask forces PA12 low on the same match");

            Pulse(1);
            Equal(0, timer.ReadDoubleWord(Counter), "the old period wraps on the following edge");
            timer.WriteDoubleWord(status, reloaded);
            timer.WriteDoubleWord(Sync, loadAtModulo);
            timer.WriteDoubleWord(compare, 3);
            timer.WriteDoubleWord(Sync, loadAtModulo | LoadReady);
            timer.WriteDoubleWord(Sync, loadAtModulo | clearLoad);
            Equal(0, timer.ReadDoubleWord(Sync) & (LoadReady | clearLoad), "CLDOK cancels the arm and clears itself");
            Pulse(5);
            Equal(5, timer.ReadDoubleWord(Counter), "the canceled load reaches an otherwise valid MOD match");
            Equal(2, timer.ReadDoubleWord(compare), "cancellation keeps the compare buffered");
            Equal(0, timer.ReadDoubleWord(status) & reloaded, "canceled load leaves RF clear");

            timer.WriteDoubleWord(Sync, loadAtModulo | LoadReady);
            Pulse(6);
            Equal(5, timer.ReadDoubleWord(Counter), "the rearmed load reaches the next MOD match");
            Equal(3, timer.ReadDoubleWord(compare), "zero LDFRQ commits the rearmed compare on the first match");
            Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, "the rearmed load clears LDOK");
            Equal(reloaded, timer.ReadDoubleWord(status) & reloaded, "the rearmed load sets RF");
            Console.WriteLine("eTMR register load frequency preserves pending values until the selected match");

            void Pulse(int count)
            {
                for(var edge = 0; edge < count; edge++)
                {
                    PulseTclk0(portB);
                }
            }

            void CheckPending(uint count, string stage)
            {
                Equal(count, timer.ReadDoubleWord(Counter), $"{stage} counter");
                Equal(3, timer.ReadDoubleWord(Modulo), $"{stage} keeps the old modulus");
                Equal(4, timer.ReadDoubleWord(compare), $"{stage} keeps the old compare");
                Equal(0, timer.ReadDoubleWord(channelMask), $"{stage} keeps the old mask");
                Equal(LoadReady, timer.ReadDoubleWord(Sync) & LoadReady, $"{stage} keeps LDOK pending");
                Equal(0, timer.ReadDoubleWord(status) & reloaded, $"{stage} leaves RF clear");
                Expect(portA.IsDrivingHigh(PWMPin), $"{stage} keeps PA12 high");
            }
        }

        public static void CheckYuntuETMRMidpointAtInitial(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);

            const int Status = 0;
            const uint LoadAtMidpoint = 2u << 6, ReloadFlag = 1u << 12, OverflowFlag = 1u << 13;
            const uint InitialValue = 2;
            timer.WriteDoubleWord(Initial, InitialValue);
            timer.WriteDoubleWord(Modulo, 5);
            timer.WriteDoubleWord(Midpoint, InitialValue);
            timer.WriteDoubleWord(Sync, CounterInit);
            timer.WriteDoubleWord(Control, 0x7701); // 120 MHz / 120.
            timer.WriteDoubleWord(Sync, LoadAtMidpoint);
            timer.WriteDoubleWord(Modulo, 9);
            timer.WriteDoubleWord(Sync, LoadAtMidpoint | LoadReady);

            RunFor(3999);
            Equal(5, timer.ReadDoubleWord(Counter), "the old MOD is still the last count");
            Equal(5, timer.ReadDoubleWord(Modulo), "MOD has not reloaded before returning to MID");
            Equal(LoadReady, timer.ReadDoubleWord(Sync) & LoadReady, "LDOK waits for MID at the next wrap");
            Equal(0, timer.ReadDoubleWord(Status) & (ReloadFlag | OverflowFlag), "no reload or overflow before the wrap");
            RunFor(1);
            Equal(InitialValue, timer.ReadDoubleWord(Counter), "the next tick returns to INIT and matches MID");
            Equal(9, timer.ReadDoubleWord(Modulo), "the MID match transfers the buffered MOD");
            Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, "the MID match consumes LDOK");
            Equal(ReloadFlag | OverflowFlag, timer.ReadDoubleWord(Status) & (ReloadFlag | OverflowFlag),
                "MID reload and overflow are both visible on the wrap tick");

            RunFor(1000);
            Equal(3, timer.ReadDoubleWord(Counter), "the new period advances past INIT on the next tick");
            Console.WriteLine("eTMR reloads at MID when the counter wraps to INIT");
        }

        public static void CheckYuntuETMRChannelMaskMode(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            const ulong Status = 0, IoStatus = 4, InterruptEnable = 0x1c, ChannelMask = 0x28;
            const ulong Channel6Control = 0x200, Channel6Value0 = 0x204, Channel6Value1 = 0x208;
            const uint Channel6 = 1u << 6, TriStateMask = Channel6 | (2u << 28), PadA12 = 1u << 12;
            const uint SetOnValue0 = 1u << 12, CompareMode = 2, PwmMode = 1, DmaEnable = 1u << 30;
            uint Read(ulong offset) => bus.ReadDoubleWord(EnhancedTimerBase + offset);
            void Write(ulong offset, uint value) => bus.WriteDoubleWord(EnhancedTimerBase + offset, value);
            bool PadHigh() => (gpioa.ReadDoubleWord(0x10) & PadA12) != 0;

            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            gpioa.OnGPIO(PWMPin, true);
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            Write(Modulo, 9);
            Write(Channel6Value0, 2);
            Write(Channel6Value1, 5);
            Write(Channel6Control, SetOnValue0 | CompareMode);
            Write(ChannelMask, TriStateMask);
            Write(InterruptEnable, Channel6);
            Write(Control, 0x7701); // 120 MHz / 120.
            Expect(!PadHigh(), "channel 6 drives its initial compare level with CHMASK set");

            RunFor(1999);
            Expect(!gpioa.IsDrivingHigh(PWMPin) && !timer.Connections[3].IsSet, "compare waits until VAL0");
            RunFor(1);
            Equal(Channel6, Read(IoStatus) & Channel6, "IOSTS reports the compare level with CHMASK set");
            Expect(gpioa.IsDrivingHigh(PWMPin) && timer.Connections[3].IsSet, "VAL0 drives PA12 and raises the compare IRQ");
            Write(Status, Channel6);
            RunFor(3000);
            Equal(0, Read(IoStatus) & Channel6, "VAL1 clears the compare output");
            Expect(!PadHigh() && timer.Connections[3].IsSet, "low compare output still drives PA12 against its input level");

            Write(Channel6Control, DmaEnable);
            Equal(Channel6, Read(Status) & Channel6, "disabling the channel preserves its pending compare flag");
            Expect(timer.Connections[3].IsSet, "DMAEN in disabled mode cannot suppress the pending compare IRQ");
            Write(Channel6Control, PwmMode | DmaEnable);
            Equal(PwmMode | DmaEnable, Read(Channel6Control), "PWM mode retains the DMAEN configuration bit");
            Expect(timer.Connections[3].IsSet, "DMAEN in PWM mode cannot suppress the pending compare IRQ");
            Equal(TriStateMask, Read(ChannelMask), "channel mode change preserves CHMASK");
            Expect(PadHigh() && !gpioa.IsDrivingHigh(PWMPin), "the same CHMASK now releases the PWM pad");
            Write(ChannelMask, 0);
            Expect(!PadHigh(), "unmasking PWM restores its drive");
            Write(ChannelMask, TriStateMask);
            bus.WriteDoubleWord(EnhancedTimerClock, 3);
            Equal(0, Read(ChannelMask), "IPC reset clears CHMASK");
            Expect(PadHigh() && !gpioa.IsDrivingHigh(PWMPin) && !timer.Connections[3].IsSet, "reset releases PA12 and the channel IRQ");
            Console.WriteLine("eTMR CHMASK controls PWM output with independent compare drive");
        }

        public static void CheckYuntuETMRPadResetOnEdge(this IMachine machine)
        {
            const ulong pinMuxC0 = 0x40014000, channel6 = EnhancedTimerBase + 0x200;
            const uint pullUp = 3, pa12 = 1u << PWMPin;
            var bus = machine.SystemBus;
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            var portC = (YuntuGPIO)machine["sysbus.gpioc"];
            uint rises = 0;

            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(pinMuxC0, 0x600 | pullUp);
            bus.WriteDoubleWord(PinMuxA12, 0x200 | pullUp);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 119);
            bus.WriteDoubleWord(channel6, 1);
            bus.WriteDoubleWord(channel6 + 8, 60);
            bus.WriteDoubleWord(EnhancedTimerBase + Control, Enable);
            Expect(portC.IsDrivingHigh(0) && portA.IsDrivingHigh(PWMPin), "CH6 drives PC0 and PA12 high");
            RunFor(500);
            Expect(!PadHigh(portC, 1) && !PadHigh(portA, pa12), "both pads drive low against their pull-ups");

            portC.OutputsChanged += ResetOnRise;
            try
            {
                RunFor(500);
                Equal(1, rises, "PC0 asserts IPC74.SWREN at the PWM wrap");
                Equal(0, bus.ReadDoubleWord(channel6), "reset clears CH6 control");
                Expect(!portC.IsDrivingHigh(0) && PadHigh(portC, 1), "reset releases PC0");
                Expect(!portA.IsDrivingHigh(PWMPin) && PadHigh(portA, pa12),
                    "the interrupted PWM edge leaves PA12 released");
            }
            finally
            {
                portC.OutputsChanged -= ResetOnRise;
            }
            Console.WriteLine("eTMR1 reset on the PC0 rising edge releases both CH6 pads");

            bool PadHigh(YuntuGPIO port, uint mask) => (port.ReadDoubleWord(0x10) & mask) != 0;

            void ResetOnRise(uint outputs)
            {
                if((outputs & 1) == 0) return;
                rises++;
                bus.WriteDoubleWord(EnhancedTimerClock, 3);
            }
        }

        public static void CheckYuntuETMRResetBetweenTriggers(this IMachine machine)
        {
            const ulong tmuClock = 0x4007d120, tmuSelect4 = 0x40048004;
            const ulong status = EnhancedTimerBase, outputTrigger = EnhancedTimerBase + 0x18;
            const uint enableInitAndMidTriggers = 3, eTMR1Init = 24, eTMR1Ext = 25;
            var bus = machine.SystemBus;
            var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
            var initRoute = (GPIO)tmu.Connections[4];
            var extRoute = (GPIO)tmu.Connections[5];
            uint initRises = 0, extRises = 0;

            SetUpFastBus(bus);
            bus.WriteDoubleWord(tmuClock, 1);
            bus.WriteDoubleWord(tmuSelect4, eTMR1Init | (eTMR1Ext << 8));
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerBase + Initial, 0);
            bus.WriteDoubleWord(EnhancedTimerBase + Midpoint, 0);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 5);
            bus.WriteDoubleWord(outputTrigger, enableInitAndMidTriggers);
            initRoute.AddStateChangedHook(ResetOnInit);
            extRoute.AddStateChangedHook(CountExt);
            try
            {
                bus.WriteDoubleWord(EnhancedTimerBase + Control, 0x7701); // 120 MHz / 120.
                RunFor(5999);
                Equal(0, initRises | extRises, "INIT and MID matches wait until the first wrap");
                RunFor(1);
                Equal(1, initRises, "the routed INIT match asserts IPC reset at the wrap");
                Equal(0, bus.ReadDoubleWord(status), "reset clears the overflow from the interrupted wrap");
                Equal(0, bus.ReadDoubleWord(outputTrigger), "OTRIG ignores the callback write while reset is held");
                Equal(0, extRises, "the interrupted wrap cannot deliver a stale MID trigger through the TMU");
                Expect(!initRoute.IsSet && !extRoute.IsSet, "both TMU outputs stay low in reset");
            }
            finally
            {
                initRoute.RemoveStateChangedHook(ResetOnInit);
                extRoute.RemoveStateChangedHook(CountExt);
            }
            Console.WriteLine("eTMR reset cancels the interrupted wrap's remaining triggers");

            void ResetOnInit(bool value)
            {
                if(value)
                {
                    initRises++;
                    bus.WriteDoubleWord(EnhancedTimerClock, 3);
                    bus.WriteDoubleWord(outputTrigger, enableInitAndMidTriggers);
                }
            }

            void CountExt(bool value)
            {
                if(value)
                {
                    extRises++;
                }
            }
        }

        public static void CheckYuntuETMRHeldReset(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var timer0 = (YuntuEnhancedTimer)machine["sysbus.etmr0"];
            var timer1 = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock - 4, 1);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            timer0.WriteDoubleWord(Control, Enable | GlobalEnable);
            void StartChannel6()
            {
                timer1.WriteDoubleWord(Modulo, 31);
                timer1.WriteDoubleWord(0x200, 0x1042); // Compare, set output and trigger on VAL0.
                timer1.WriteDoubleWord(0x204, 4);
                timer1.WriteDoubleWord(0x208, 32);
                timer1.WriteDoubleWord(0x18, 0x170000); // 24 bus cycles on the trigger.
                timer1.WriteDoubleWord(0x1c, 1u << 6);
                timer1.WriteDoubleWord(Sync, GlobalBase);
                timer1.WriteDoubleWord(Control, Enable);
            }
            void CheckChannel6(bool active)
            {
                Expect(gpioa.IsDrivingHigh(PWMPin) == active, "PA12 compare output state");
                Expect(timer1.Connections[3].IsSet == active, "channel-pair IRQ state");
                Expect(timer1.ExtTrigger.IsSet == active, "TMU trigger state");
            }
            StartChannel6();
            RunFor(34);
            Equal(4, timer1.ReadDoubleWord(Counter), "eTMR1 reaches compare before reset");
            Equal(4, timer0.ReadDoubleWord(Counter), "eTMR0 follows eTMR1's global base");
            CheckChannel6(true);

            bus.WriteDoubleWord(EnhancedTimerClock, 3);
            Equal(0, timer1.ReadDoubleWord(Counter), "CTRL74.SWREN clears the eTMR1 counter");
            Equal(0, timer1.ReadDoubleWord(0), "reset clears the status flags");
            CheckChannel6(false);
            bus.WriteDoubleWord(EnhancedTimerBase + Initial, 12);
            bus.WriteDoubleWord(EnhancedCounter, 20);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 8);
            bus.WriteDoubleWord(EnhancedTimerBase + 0x200, 0x1042);
            bus.WriteDoubleWord(EnhancedTimerBase + Sync, GlobalBase);
            bus.WriteDoubleWord(EnhancedTimerBase + Control, Enable);
            RunFor(100);
            Equal(0, timer1.ReadDoubleWord(Initial), "INIT writes are ignored while reset is asserted");
            Equal(0, timer1.ReadDoubleWord(Counter), "CNT writes are ignored while reset is asserted");
            Equal(0xffff, timer1.ReadDoubleWord(Modulo), "MOD remains at reset value");
            Equal(0, timer1.ReadDoubleWord(Sync), "SYNC remains at reset value");
            Equal(0, timer1.ReadDoubleWord(Control), "CTRL remains at reset value");
            Equal(4, timer0.ReadDoubleWord(Counter), "writes during reset cannot restart a GLOB follower");
            CheckChannel6(false);

            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            RunFor(100);
            Equal(0, timer1.ReadDoubleWord(Counter), "releasing reset alone leaves the timer stopped");
            CheckChannel6(false);
            StartChannel6();
            RunFor(33);
            Equal(3, timer1.ReadDoubleWord(Counter), "reprogrammed timer is one ns before its first compare");
            CheckChannel6(false);
            RunFor(1);
            Equal(4, timer1.ReadDoubleWord(Counter), "compare occurs at the fourth tick after reprogramming");
            CheckChannel6(true);
            Console.WriteLine("eTMR holds reset state until IPC releases SWREN");
        }

        public static void CheckYuntuETMRSplitTimeBase(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var timers = new YuntuEnhancedTimer[6];
            SetUpFastBus(bus);
            for(var index = 0; index < timers.Length; index++)
            {
                bus.WriteDoubleWord(EnhancedTimerClock - 4 + (ulong)index * 4, 1);
                var timer = (YuntuEnhancedTimer)machine[$"sysbus.etmr{index}"];
                timers[index] = timer;
                timer.WriteDoubleWord(Control, Enable | GlobalEnable);
            }
            void CheckCounters(uint group0, uint group1, string stage)
            {
                for(var index = 0; index < timers.Length; index++)
                {
                    Equal(index < 4 ? group0 : group1, timers[index].ReadDoubleWord(Counter), $"eTMR{index} {stage}");
                }
            }
            bus.WriteDoubleWord(CIMTimerOptions, SplitTimeBase);
            timers[3].WriteDoubleWord(Sync, GlobalBase);
            RunFor(217);
            CheckCounters(26, 0, "after eTMR3 starts the first group");
            timers[5].WriteDoubleWord(Sync, GlobalBase);
            RunFor(84);
            CheckCounters(36, 10, "after eTMR5 starts the second group");
            timers[3].WriteDoubleWord(Sync, 0);
            RunFor(100);
            CheckCounters(36, 22, "after clearing the only source for the first group");

            bus.WriteDoubleWord(CIMTimerOptions, 0);
            RunFor(7);
            CheckCounters(36, 22, "one ns before the next tick with the base merged");
            RunFor(1);
            CheckCounters(37, 23, "after resuming from the previous phase with the base merged");
            bus.WriteDoubleWord(CIMTimerOptions, SplitTimeBase);
            RunFor(29);
            CheckCounters(37, 26, "after splitting while the second group's source remains high");
            timers[5].WriteDoubleWord(Sync, 0);
            RunFor(1_000);
            CheckCounters(37, 26, "after clearing the second group's last source");
            Console.WriteLine("CIM splits and merges the eTMR global time base");
        }

        public static void CheckYuntuCIMTimerTiming(this IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20001000;
            const ulong clockOptions = CIMTimerOptions - sizeof(uint);
            const uint faultSources = 0x21, captureSources = 1u << 8, timer1Signal = 1u << 1;
            const uint clocks = (faultSources << 16) | (2u << 2), options = captureSources | timer1Signal;
            const uint clockWrite = clocks | (1u << 31), optionWrite = options | (1u << 7);
            const uint hardwareLoad = LoadRegistersAndCounterOnHardware | Trigger1Enable, newModulo = 41;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var cim = (YuntuChipIntegration)machine["sysbus.cim"];
            var sync = (GPIO)cim.Connections[1];
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, 127);
            bus.WriteDoubleWord(EnhancedTimerBase + Control, Enable);
            bus.WriteDoubleWord(EnhancedTimerBase + Sync, hardwareLoad);
            bus.WriteDoubleWord(EnhancedTimerBase + Modulo, newModulo);
            bus.WriteDoubleWord(EnhancedTimerBase + Sync, hardwareLoad | LoadReady);
            Equal(127, bus.ReadDoubleWord(EnhancedTimerBase + Modulo), "eTMR1 awaits the CIM sync edge");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // Both STMIA beats occur at 1000 ns. Separate STRs clear the routes at 1500 and 1700 ns.
            cpu.AssembleBlock(entry, $@"
movw r0, #{clockOptions & 0xffff}
movt r0, #{clockOptions >> 16}
movw r1, #{clockWrite & 0xffff}
movt r1, #{clockWrite >> 16}
movw r2, #{optionWrite & 0xffff}
movt r2, #{optionWrite >> 16}
mov r3, r0
movs r6, #0
movw r7, #{EnhancedTimerBase & 0xffff}
movt r7, #{EnhancedTimerBase >> 16}
stmia.w r0!, {{r1-r2}}
ldr.n r4, [r3]
ldr.n r5, [r3, #4]
ldr.n r7, [r7, #{Modulo}]
nop
str.n r6, [r3, #4]
nop
str.n r6, [r3]
wfi
b .");
            var writes = new List<(long Offset, uint Value)>();
            var events = new List<(ulong Time, string Signal, uint Value)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }
            void RecordFault() => events.Add((machine.ClockSource.CurrentValue.Ticks - start, "fault", cim.TimerFaultSources));
            void RecordCapture() => events.Add((machine.ClockSource.CurrentValue.Ticks - start, "capture", cim.TimerCaptureSources));
            void RecordSync(bool high) => events.Add((machine.ClockSource.CurrentValue.Ticks - start, "sync", high ? 1u : 0u));

            bus.SetHookBeforePeripheralWrite<uint>(cim, RecordWrite);
            cim.TimerFaultSourcesChanged += RecordFault;
            cim.TimerCaptureSourcesChanged += RecordCapture;
            sync.AddStateChangedHook(RecordSync);
            try
            {
                cpu.IsHalted = false;
                RunFor(3_000);
            }
            finally
            {
                cpu.IsHalted = true;
                sync.RemoveStateChangedHook(RecordSync);
                cim.TimerCaptureSourcesChanged -= RecordCapture;
                cim.TimerFaultSourcesChanged -= RecordFault;
                bus.SetHookBeforePeripheralWrite<uint>(cim, null);
            }
            Expect(writes.Count == 4 && writes[0] == (0x18, clockWrite) && writes[1] == (0x1c, optionWrite)
                && writes[2] == (0x1c, 0u) && writes[3] == (0x18, 0u),
                $"Expected two CIM STMIA beats and two clears, got {string.Join(", ", writes)}");
            Expect(events.Count == 6 && events[0] == (1_000UL, "fault", faultSources)
                && events[1] == (1_000UL, "capture", captureSources) && events[2] == (1_000UL, "sync", 1u)
                && events[3] == (1_500UL, "capture", 0u) && events[4] == (1_500UL, "sync", 0u)
                && events[5] == (1_700UL, "fault", 0u), $"Unexpected CIM events (ns, signal, value) {string.Join(", ", events)}");
            Equal(clockOptions + 8, cpu.GetRegister(0).RawValue, "STMIA advances past both CIM timer registers");
            Equal(clocks, cpu.GetRegister(4).RawValue, "guest reads the masked CIM timer clock and fault selections");
            Equal(options, cpu.GetRegister(5).RawValue, "guest reads the masked CIM capture and sync selections");
            Equal(newModulo, cpu.GetRegister(7).RawValue, "guest observes eTMR1 reload from the CIM rising edge");
            Equal(0, bus.ReadDoubleWord(EnhancedTimerBase + Sync) & LoadReady, "eTMR1 consumes LDOK");
            Console.WriteLine("Guest CIM timer STMIA changes both routes at 1000 ns and reloads eTMR1 once");
        }

        public static void CheckYuntuETMRCIMSync(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var timers = new YuntuEnhancedTimer[6];
            SetUpFastBus(bus);
            for(var index = 0; index < timers.Length; index++)
            {
                var timer = (YuntuEnhancedTimer)machine[$"sysbus.etmr{index}"];
                timers[index] = timer;
                bus.WriteDoubleWord(EnhancedTimerClock - 4 + (ulong)index * 4, 1);
                timer.WriteDoubleWord(Initial, (uint)index + 2);
                timer.WriteDoubleWord(Modulo, 31);
                timer.WriteDoubleWord(Control, Enable);
                timer.WriteDoubleWord(Sync, LoadRegistersAndCounterOnHardware | Trigger1Enable);
                timer.WriteDoubleWord(Modulo, (uint)index + 40);
                timer.WriteDoubleWord(Sync, LoadRegistersAndCounterOnHardware | Trigger1Enable | LoadReady);
            }
            RunFor(84);
            var signals = 0u;
            for(var index = 0; index < timers.Length; index++)
            {
                var timer = timers[index];
                Equal(10, timer.ReadDoubleWord(Counter), $"eTMR{index} continues before its own CIM trigger");
                Equal(31, timer.ReadDoubleWord(Modulo), $"eTMR{index} has a pending modulo");
                signals |= 1u << index;
                bus.WriteDoubleWord(CIMTimerOptions, signals | 0xc0);
                Equal(signals, bus.ReadDoubleWord(CIMTimerOptions), "the six SS1C bits read back and reserved bits stay clear");
                Equal((uint)index + 2, timer.ReadDoubleWord(Counter), $"CIM reloads eTMR{index} from INIT");
                Equal((uint)index + 40, timer.ReadDoubleWord(Modulo), $"CIM loads the pending eTMR{index} modulo");
                Equal(0, timer.ReadDoubleWord(Sync) & LoadReady, $"eTMR{index} clears LDOK when loading");
            }
            var timer1 = timers[1];
            RunFor(7);
            Equal(3, timer1.ReadDoubleWord(Counter), "the counter holds INIT until the next bus tick");
            RunFor(1);
            Equal(4, timer1.ReadDoubleWord(Counter), "the counter increments on the next bus tick");

            timer1.WriteDoubleWord(Modulo, 52);
            timer1.WriteDoubleWord(Sync, LoadRegistersAndCounterOnHardware | Trigger1Enable | LoadReady);
            bus.WriteDoubleWord(CIMTimerOptions, signals);
            Equal(41, timer1.ReadDoubleWord(Modulo), "rewriting an asserted SS1C does not make another rising edge");
            var timer1Signal = 1u << 1;
            bus.WriteDoubleWord(CIMTimerOptions, signals & ~timer1Signal);
            Equal(41, timer1.ReadDoubleWord(Modulo), "the falling edge does not reload");
            timer1.WriteDoubleWord(Sync, LoadRegistersAndCounterOnHardware | LoadReady);
            bus.WriteDoubleWord(CIMTimerOptions, signals);
            Equal(41, timer1.ReadDoubleWord(Modulo), "TRIG1EN blocks the CIM trigger when clear");
            timer1.WriteDoubleWord(Sync, LoadRegistersAndCounterOnHardware | Trigger1Enable | LoadReady);
            Equal(41, timer1.ReadDoubleWord(Modulo), "setting TRIG1EN while SS1C is high does not make an edge");
            bus.WriteDoubleWord(CIMTimerOptions, signals & ~timer1Signal);
            bus.WriteDoubleWord(CIMTimerOptions, signals);
            Equal(52, timer1.ReadDoubleWord(Modulo), "the next CIM rising edge consumes LDOK");
            Equal(3, timer1.ReadDoubleWord(Counter), "counter also reloads on the new edge");

            const int Status = 0;
            const uint ReloadFlag = 1u << 12, SoftwareTrigger = 1u << 16;
            const uint LoadOnSoftwareTrigger = 0x9d0; // REGLD=3, CNTLD=2, TRIGS0=TRIGS1=1.
            timer1.WriteDoubleWord(Status, ReloadFlag);
            timer1.WriteDoubleWord(Sync, LoadOnSoftwareTrigger);
            timer1.WriteDoubleWord(Modulo, 53);
            RunFor(34);
            var frozenCounter = timer1.ReadDoubleWord(Counter);
            Expect(frozenCounter > 3, "counter advances past INIT before clock gating");
            bus.WriteDoubleWord(EnhancedTimerClock, 0);
            timer1.WriteDoubleWord(Sync, LoadOnSoftwareTrigger | LoadReady | SoftwareTrigger);
            Equal(frozenCounter, timer1.ReadDoubleWord(Counter), "SWTRIG cannot reload CNT without a bus clock");
            Equal(52, timer1.ReadDoubleWord(Modulo), "SWTRIG leaves MOD pending while clock gated");
            Equal(LoadReady, timer1.ReadDoubleWord(Sync) & LoadReady, "the clock-gated access leaves LDOK set");
            Equal(0, timer1.ReadDoubleWord(Status) & ReloadFlag, "the clock-gated access does not report a reload");

            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            Equal(52, timer1.ReadDoubleWord(Modulo), "reopening the gate does not replay the strobe");
            timer1.WriteDoubleWord(Sync, LoadOnSoftwareTrigger | SoftwareTrigger);
            Equal(53, timer1.ReadDoubleWord(Modulo), "a new SWTRIG reloads MOD after the clock resumes");
            Equal(3, timer1.ReadDoubleWord(Counter), "a new SWTRIG reloads CNT from INIT");
            Equal(0, timer1.ReadDoubleWord(Sync) & LoadReady, "successful software trigger consumes LDOK");
            Equal(ReloadFlag, timer1.ReadDoubleWord(Status) & ReloadFlag, "successful software trigger sets RF");
            Console.WriteLine("CIM SS1C drives individual eTMR HWTRIG1 inputs");
        }

        public static void CheckYuntuETMRCounterInitialSource(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var timer1 = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var timer3 = (YuntuEnhancedTimer)machine["sysbus.etmr3"];
            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerClock + 8, 1);
            CheckResetMidpoint(bus, timer1, timer3);
            bus.WriteDoubleWord(PinMuxA12, 0x200);

            timer1.WriteDoubleWord(Initial, 0x10003);
            timer1.WriteDoubleWord(Counter, 0x10009);
            Equal(9, timer1.ReadDoubleWord(Counter), "disabled 16-bit counter uses the written CNT value with CNTINIT=0");
            timer1.WriteDoubleWord(Sync, CounterInit);
            timer1.WriteDoubleWord(Counter, 0x10009);
            Equal(3, timer1.ReadDoubleWord(Counter), "disabled 16-bit counter uses INIT with CNTINIT=1");
            timer3.WriteDoubleWord(Initial, 0x12345678);
            timer3.WriteDoubleWord(Counter, 0x98765432);
            Equal(0x98765432, timer3.ReadDoubleWord(Counter), "disabled 32-bit counter accepts the full written CNT");
            timer3.WriteDoubleWord(Sync, CounterInit);
            timer3.WriteDoubleWord(Counter, 0);
            Equal(0x12345678, timer3.ReadDoubleWord(Counter), "disabled 32-bit counter loads the full INIT");

            timer1.WriteDoubleWord(Initial, 7);
            timer1.WriteDoubleWord(0x34, 31);
            timer1.WriteDoubleWord(0x200, 1); // Channel 6 PWM.
            timer1.WriteDoubleWord(0x208, 8);
            timer1.WriteDoubleWord(Control, Enable);
            Equal(7, timer1.ReadDoubleWord(Counter), "enabling with CNTINIT=1 loads the latest INIT");
            RunFor(8);
            Expect(gpioa.IsDrivingHigh(PWMPin), "PWM is high before first count after INIT");
            RunFor(1);
            Equal(8, timer1.ReadDoubleWord(Counter), "the first bus tick takes the counter from INIT to VAL1");
            Expect(!gpioa.IsDrivingHigh(PWMPin), "PWM falls at the first comparison");
            timer1.WriteDoubleWord(Sync, 0);
            timer1.WriteDoubleWord(Counter, 9);
            Equal(7, timer1.ReadDoubleWord(Counter), "writing an enabled CNT reloads INIT regardless of CNTINIT");
            Expect(gpioa.IsDrivingHigh(PWMPin), "reloading INIT restores the PWM level");
            Console.WriteLine("eTMR CNT writes use the documented initial source");
        }

        private static void CheckResetMidpoint(IBusController bus, YuntuEnhancedTimer timer1, YuntuEnhancedTimer timer3)
        {
            const int outputTrigger = 0x18;
            const uint matchMidpoint = 1u << 1;
            const uint oneMicrosecondCounter = (119u << 8) | Enable; // 120 MHz / 120.
            const ulong timer3Clock = EnhancedTimerClock + 8;

            Equal(0xff, timer1.ReadDoubleWord(Midpoint), "16-bit eTMR reset MID");
            Equal(0xffff, timer3.ReadDoubleWord(Midpoint), "32-bit eTMR3 reset MID");
            timer1.WriteDoubleWord(Counter, 0xfe);
            timer3.WriteDoubleWord(Counter, 0xfffe);
            timer1.WriteDoubleWord(outputTrigger, matchMidpoint);
            timer3.WriteDoubleWord(outputTrigger, matchMidpoint);
            timer1.WriteDoubleWord(Control, oneMicrosecondCounter);
            timer3.WriteDoubleWord(Control, oneMicrosecondCounter);
            RunFor(999);
            Expect(!timer1.ExtTrigger.IsSet && !timer3.ExtTrigger.IsSet, "MIDTEN waits for each reset midpoint");
            RunFor(1);
            Equal(0xff, timer1.ReadDoubleWord(Counter), "16-bit counter matches its reset midpoint");
            Equal(0xffff, timer3.ReadDoubleWord(Counter), "32-bit counter matches its reset midpoint");
            Expect(timer1.ExtTrigger.IsSet && timer3.ExtTrigger.IsSet, "both reset midpoint matches raise EXT_TRIG");
            RunFor(8);
            Expect(timer1.ExtTrigger.IsSet && timer3.ExtTrigger.IsSet, "reset TWD holds the pulse for one fast bus cycle");
            RunFor(1);
            Expect(!timer1.ExtTrigger.IsSet && !timer3.ExtTrigger.IsSet, "default trigger pulses end at the next bus-cycle deadline");

            timer1.WriteDoubleWord(Midpoint, 4);
            timer3.WriteDoubleWord(Midpoint, 0x12345678);
            bus.WriteDoubleWord(EnhancedTimerClock, 3);
            bus.WriteDoubleWord(timer3Clock, 3);
            Equal(0xff, timer1.ReadDoubleWord(Midpoint), "IPC reset restores the 16-bit eTMR midpoint");
            Equal(0xffff, timer3.ReadDoubleWord(Midpoint), "IPC reset restores the 32-bit eTMR3 midpoint");
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(timer3Clock, 1);
        }

        public static void CheckYuntuETMRDebugHalt(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
            var timer0 = (YuntuEnhancedTimer)machine["sysbus.etmr0"];
            var timer1 = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var timer2 = (YuntuEnhancedTimer)machine["sysbus.etmr2"];
            cpu.Clocked = false;
            Expect(!cpu.DebugHalt.IsSet, "disabling the CPU clock leaves debug halt low");
            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock - 4, 1);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(EnhancedTimerClock + 4, 1);
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            bus.WriteDoubleWord(PinMuxB1, 0x400);
            timer0.WriteDoubleWord(Control, Enable | DebugDisable);
            timer1.WriteDoubleWord(0x34, 119);
            timer1.WriteDoubleWord(0x200, 1); // Channel 6 PWM.
            timer1.WriteDoubleWord(0x208, 60);
            timer1.WriteDoubleWord(Control, Enable);
            timer2.WriteDoubleWord(Control, Enable | ExternalClockDivided);
            PulseTclk0(gpiob);
            RunFor(217);
            Equal(26, timer1.ReadDoubleWord(Counter), "counter advances while the core clock is gated");
            Expect(gpioa.IsDrivingHigh(PWMPin), "PWM starts high");
            cpu.HaltedByDebugger = true;
            Expect(cpu.DebugHalt.IsSet, "debugger halt reaches the platform");
            PulseTclk0(gpiob);
            PulseTclk0(gpiob);
            PulseTclk0(gpiob);
            RunFor(400);
            Equal(26, timer1.ReadDoubleWord(Counter), "DBGDIS=0 freezes the internal counter");
            Equal(74, timer0.ReadDoubleWord(Counter), "DBGDIS=1 permits counting in debug");
            Equal(0, timer2.ReadDoubleWord(Counter), "halt blocks external edges");
            Expect(gpioa.IsDrivingHigh(PWMPin), "PWM holds its level during debug halt");
            timer0.WriteDoubleWord(Control, Enable);
            RunFor(1_000);
            Equal(74, timer0.ReadDoubleWord(Counter), "clearing DBGDIS freezes an active debug session");
            timer0.WriteDoubleWord(Control, Enable | DebugDisable);
            RunFor(100);
            Equal(86, timer0.ReadDoubleWord(Counter), "setting DBGDIS resumes counting in debug");
            cpu.HaltedByDebugger = false;
            PulseTclk0(gpiob);
            Equal(1, timer2.ReadDoubleWord(Counter), "the next external edge completes the prior prescaler phase");
            RunFor(282);
            Equal(59, timer1.ReadDoubleWord(Counter), "debug resume preserves the fractional deadline");
            Expect(gpioa.IsDrivingHigh(PWMPin), "PWM remains high one ns before the compare");
            RunFor(1);
            Equal(60, timer1.ReadDoubleWord(Counter), "counter reaches the compare after 500 active ns");
            Expect(!gpioa.IsDrivingHigh(PWMPin), "PWM falls on the resumed compare");
            Console.WriteLine("eTMR DBGDIS preserves internal and external counter phase");
        }

        public static void CheckYuntuETMRGlobalCounter(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
            var timer0 = (YuntuEnhancedTimer)machine["sysbus.etmr0"];
            var timer1 = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var timer2 = (YuntuEnhancedTimer)machine["sysbus.etmr2"];
            var timer3 = (YuntuEnhancedTimer)machine["sysbus.etmr3"];
            var timer4 = (YuntuEnhancedTimer)machine["sysbus.etmr4"];
            var timer5 = (YuntuEnhancedTimer)machine["sysbus.etmr5"];
            SetUpFastBus(bus);
            for(var clock = EnhancedTimerClock - 4; clock <= EnhancedTimer5Clock; clock += 4)
            {
                bus.WriteDoubleWord(clock, 1);
            }
            bus.WriteDoubleWord(PinMuxA12, 0x200);
            bus.WriteDoubleWord(PinMuxB1, 0x400);
            timer0.WriteDoubleWord(Control, Enable | GlobalEnable);
            timer1.WriteDoubleWord(0x34, 119);
            timer1.WriteDoubleWord(0x200, 1); // Channel 6 PWM.
            timer1.WriteDoubleWord(0x208, 60);
            timer1.WriteDoubleWord(Control, Enable | GlobalEnable);
            timer2.WriteDoubleWord(Control, Enable);
            timer3.WriteDoubleWord(Control, Enable | GlobalEnable | ExternalClockDivided);
            timer4.WriteDoubleWord(Control, Enable | GlobalEnable);

            PulseTclk0(gpiob);
            PulseTclk0(gpiob);
            RunFor(220);
            Equal(0, timer0.ReadDoubleWord(Counter), "GLOBEN waits for a global base");
            Equal(0, timer1.ReadDoubleWord(Counter), "both internal followers wait");
            Equal(0, timer3.ReadDoubleWord(Counter), "the external follower ignores edges while waiting");
            Equal(26, timer2.ReadDoubleWord(Counter), "an independent timer runs with all GLOB bits clear");

            timer4.WriteDoubleWord(Sync, GlobalBase);
            PulseTclk0(gpiob);
            RunFor(217);
            Equal(26, timer0.ReadDoubleWord(Counter), "global base starts a remote counter");
            Equal(26, timer1.ReadDoubleWord(Counter), "both followers share the start instant");
            Equal(26, timer4.ReadDoubleWord(Counter), "a timer also sees its own GLOB bit");
            timer5.WriteDoubleWord(Sync, GlobalBase);
            timer4.WriteDoubleWord(Sync, 0);
            PulseTclk0(gpiob);
            RunFor(84);
            Equal(36, timer1.ReadDoubleWord(Counter), "an independent producer keeps the global base high");
            Equal(1, timer3.ReadDoubleWord(Counter), "the external follower counts active edges through its prescaler");
            Equal(0, timer5.ReadDoubleWord(Counter), "the producer does not require its own counter to be enabled");

            PulseTclk0(gpiob);
            timer5.WriteDoubleWord(Sync, 0);
            PulseTclk0(gpiob);
            PulseTclk0(gpiob);
            RunFor(2_000);
            Equal(36, timer1.ReadDoubleWord(Counter), "clearing the last GLOB pauses the internal counter");
            Equal(1, timer3.ReadDoubleWord(Counter), "clearing the last GLOB blocks external edges");
            Equal(302, timer2.ReadDoubleWord(Counter), "the independent timer continues while followers pause");
            Expect(gpioa.IsDrivingHigh(PWMPin), "PWM holds its level while the global base is low");

            timer5.WriteDoubleWord(Sync, GlobalBase);
            PulseTclk0(gpiob);
            Equal(2, timer3.ReadDoubleWord(Counter), "the external follower keeps its partial prescaler phase");
            RunFor(198);
            Equal(59, timer1.ReadDoubleWord(Counter), "one ns before the resumed compare");
            Expect(gpioa.IsDrivingHigh(PWMPin), "PWM remains high one ns before the compare");
            RunFor(1);
            Equal(60, timer1.ReadDoubleWord(Counter), "the resumed compare shares the original phase");
            Expect(!gpioa.IsDrivingHigh(PWMPin), "the PWM compare reaches PA12");
            bus.WriteDoubleWord(EnhancedTimer5Clock, 3);
            Equal(0, timer5.ReadDoubleWord(Sync), "reset clears the last asserted GLOB");
            RunFor(100);
            Equal(60, timer1.ReadDoubleWord(Counter), "reset of the only producer stops the followers");
            timer0.WriteDoubleWord(Control, Enable);
            RunFor(100);
            Equal(72, timer0.ReadDoubleWord(Counter), "clearing GLOBEN returns the counter to independent operation");
            Console.WriteLine("eTMR GLOB and GLOBEN synchronize counters across the platform");
        }

        public static void CheckYuntuETMRAndPTMRClockPhase(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioa"];
            var periodicTimer = (YuntuPeriodicTimer)machine["sysbus.periodicTimer"];

            SetUpFastBus(bus);
            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(PeriodicTimerClock, 1);
            Equal(120_000_000, clock.SlowBusFrequency, "pTMR input clock");

            bus.WriteDoubleWord(PinMuxA12, 0x200);
            bus.WriteDoubleWord(EnhancedTimerBase + 0x34, 119); // Modulus.
            bus.WriteDoubleWord(EnhancedTimerBase + 0x200, 1); // Channel 6 PWM.
            bus.WriteDoubleWord(EnhancedTimerBase + 0x208, 60); // Channel 6 falling edge.
            bus.WriteDoubleWord(EnhancedTimerBase + 0x10, 1);
            bus.WriteDoubleWord(PeriodicTimerBase + 0x100, 59); // Channel 0 reload.
            bus.WriteDoubleWord(PeriodicTimerBase + 0x108, 3); // Channel enabled with interrupt.
            bus.WriteDoubleWord(PeriodicTimerBase, 1);
            RunFor(217);
            Equal(26, bus.ReadDoubleWord(EnhancedCounter), "eTMR count before gating");
            Equal(33, bus.ReadDoubleWord(PeriodicCounter), "pTMR count before gating");
            Expect(gpio.IsDrivingHigh(PWMPin), "PWM drives high before gating");

            bus.WriteDoubleWord(EnhancedTimerClock, 0);
            bus.WriteDoubleWord(PeriodicTimerClock, 0);
            RunFor(10_000);
            Equal(26, bus.ReadDoubleWord(EnhancedCounter), "eTMR count holds while gated");
            Equal(33, bus.ReadDoubleWord(PeriodicCounter), "pTMR count holds while gated");
            Expect(!periodicTimer.Channel0.IsSet, "pTMR remains quiet while gated");

            bus.WriteDoubleWord(EnhancedTimerClock, 1);
            bus.WriteDoubleWord(PeriodicTimerClock, 1);
            RunFor(282);
            Equal(59, bus.ReadDoubleWord(EnhancedCounter), "eTMR count one ns before compare");
            Equal(0, bus.ReadDoubleWord(PeriodicCounter), "pTMR count one ns before reload");
            Expect(gpio.IsDrivingHigh(PWMPin), "PWM stays high until compare");
            Expect(!periodicTimer.Channel0.IsSet, "pTMR interrupt stays low until reload");
            RunFor(1);
            Equal(60, bus.ReadDoubleWord(EnhancedCounter), "eTMR count at compare");
            Equal(59, bus.ReadDoubleWord(PeriodicCounter), "pTMR count after reload");
            Equal(1, bus.ReadDoubleWord(PeriodicFlag), "pTMR reload flag");
            Expect(!gpio.IsDrivingHigh(PWMPin), "PWM falls at compare");
            Expect(periodicTimer.Channel0.IsSet, "pTMR interrupt asserts at reload");
            Console.WriteLine("eTMR PWM and pTMR IRQ retain their fractional clock phase");
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void SetUpFastBus(IBusController bus)
        {
            bus.WriteDoubleWord(ClockDividers, 0);
            bus.WriteDoubleWord(PLLControl, 0xe0001);
            bus.WriteDoubleWord(SystemClock, 1);
            RunFor(820_000);
        }

        private static void PulseTclk0(YuntuGPIO port)
        {
            port.OnGPIO(1, true);
            port.OnGPIO(1, false);
        }

        private static void Equal(ulong expected, ulong actual, string description)
        {
            Expect(actual == expected, $"{description}: expected 0x{expected:x}, got 0x{actual:x}");
        }

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }

        private const int PWMPin = 12;
        private const ulong PinMuxA12 = 0x40012030, PinMuxB1 = 0x40013004;
        private const int Counter = 8, Control = 0x10, Sync = 0x14, Initial = 0x30, Modulo = 0x34, Midpoint = 0x3c;
        private const uint Enable = 1, GlobalEnable = 1u << 1, DebugDisable = 1u << 15, GlobalBase = 1u << 31;
        private const uint LoadReady = 1, CounterInit = 1u << 2, Trigger1Enable = 1u << 18;
        private const uint LoadRegistersAndCounterOnHardware = 0xae0; // REGLD=3, CNTLD=2, TRIGS0=TRIGS1=2.
        private const uint SplitTimeBase = 1u << 14;
        private const uint ExternalClockDivided = 0x110; // TCLK_IN0, divide by two.
        private const ulong SystemClock = 0x4007c000, ClockDividers = 0x4007c004, PLLControl = 0x4007c020;
        private const ulong CIMTimerOptions = 0x4007b01c;
        private const ulong EnhancedTimerClock = 0x4007d128, PeriodicTimerClock = 0x4007d168;
        private const ulong EnhancedTimer5Clock = 0x4007d138;
        private const ulong EnhancedTimerBase = 0x4004a000, EnhancedCounter = EnhancedTimerBase + 8;
        private const ulong PeriodicTimerBase = 0x4005a000, PeriodicCounter = PeriodicTimerBase + 0x104;
        private const ulong PeriodicFlag = PeriodicTimerBase + 0x10c;
    }
}
