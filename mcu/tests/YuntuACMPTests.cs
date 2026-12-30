using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuACMPTests
    {
        public static void CheckYuntuACMPDACReferences(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint halfScaleDAC = 0x8001, supplyReference = 2, softwareReset = 2;
            const uint bothEdges = RisingEdgeSelect | FallingEdgeSelect;
            const uint comparisonControl = bothEdges | PositiveInputPin | Enable;
            const uint edgeFlags = RisingFlag | FallingFlag;
            comparator.SetReferenceMillivolts(3300, 5000);
            bus.WriteDoubleWord(ClockControl, 1);
            adc.SetSample(0, 0x800);
            bus.WriteDoubleWord(Dac, halfScaleDAC);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparisonControl);
            CheckOutput(comparator, false, false, "half-scale equals the external DAC threshold");
            adc.SetSample(0, 0x801);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "one code above the external DAC threshold");

            bus.WriteDoubleWord(Status, edgeFlags);
            bus.WriteDoubleWord(Dac, halfScaleDAC | supplyReference);
            CheckStatus(bus, comparator, FallingFlag, true, "selecting VDDA raises the DAC threshold");
            bus.WriteDoubleWord(Status, edgeFlags);
            adc.SetSample(0, 3103);
            CheckStatus(bus, comparator, 0, false, "3103 is below the 2.5 V threshold at VREFH=3.3 V");
            adc.SetSample(0, 3104);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "3104 is above the 2.5 V threshold at VREFH=3.3 V");

            bus.WriteDoubleWord(ClockControl, softwareReset);
            if(bus.ReadDoubleWord(Dac) != 0)
            {
                throw new RecoverableException("IPC reset did not clear the ACMP DAC register");
            }
            CheckOutput(comparator, false, false, "IPC reset clears output and IRQ");
            bus.WriteDoubleWord(ClockControl, 1);
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(Dac, halfScaleDAC | supplyReference);
            bus.WriteDoubleWord(Control, comparisonControl);
            CheckOutput(comparator, false, false, "VDDA remains at 5 V after peripheral reset");
            bus.WriteDoubleWord(Dac, halfScaleDAC);
            CheckOutput(comparator, true, false, "VREFH remains at 3.3 V after peripheral reset");
            Console.WriteLine("ACMP DAC reference checks passed");
        }

        public static void CheckYuntuACMPPadRouting(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            const uint sircDividedByTwelve = 0x000b0201, gpioAClockControl = 0x4007d1ac;
            const uint watchdogControl = 0x4006b00c, portAPin4 = 0x40012010, portEPin3 = 0x4001600c;
            const uint gpioAInterruptFlags = 0x4001101c, gpioAPin4Control = 0x40011090;
            const uint gpioEOutput = 0x40011400, gpioEInput = 0x40011410, gpioEOutputEnable = 0x40011414;
            const uint pe3 = 1 << 3, pa4 = 1 << 4, bothGpioEdges = 11;
            const uint comparisonControl = RisingEdgeSelect | FallingEdgeSelect | PositiveInputPin | Enable;
            const uint directOutput = comparisonControl | (1 << 20);
            bus.WriteDoubleWord(ClockControl, sircDividedByTwelve);
            bus.WriteDoubleWord(gpioAClockControl, 1);
            bus.WriteDoubleWord(watchdogControl, 1);
            bus.WriteDoubleWord(portAPin4, 4 << 8);
            bus.WriteDoubleWord(portEPin3, 7 << 8);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, 0x104);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparisonControl);
            adc.SetSample(0, 0x900);
            RunFor(2000);
            CheckPads(false, false, "both pads remain low while the comparator filter qualifies the input");
            CheckOutput(comparator, false, false, "filtered comparator output and IRQ are pending");

            bus.WriteDoubleWord(Control, directOutput);
            CheckPads(true, true, "direct output bypasses the filter on both pads");
            CheckOutput(comparator, false, false, "selecting direct pad output leaves internal qualification pending");
            RunFor(2100);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "filtered output and IRQ assert after qualification");

            bus.WriteDoubleWord(gpioAPin4Control, bothGpioEdges);
            bus.WriteDoubleWord(portAPin4, 5 << 8);
            CheckPads(true, true, "PA4 stays high when the mux selects the high watchdog output");
            CheckPortAInterrupt(false, "switching between high sources does not trigger GPIOA");
            adc.SetSample(0, 0x700);
            CheckPads(true, false, "PE3 follows direct comparator output while PA4 follows the watchdog");
            CheckOutput(comparator, true, true, "the internal comparator output remains high during qualification");
            CheckPortAInterrupt(false, "a comparator edge does not reach PA4 with the watchdog selected");
            bus.WriteDoubleWord(portAPin4, 4 << 8);
            CheckPads(false, false, "PA4 goes low when the mux returns to the comparator");
            CheckPortAInterrupt(true, "a high-to-low mux handoff sets the PA4 edge flag and GPIOA IRQ");

            bus.WriteDoubleWord(gpioEOutput, pe3);
            bus.WriteDoubleWord(gpioEOutputEnable, pe3);
            CheckPortEInput(false, "the comparator's low drive takes precedence over the GPIO output latch");
            bus.WriteDoubleWord(Control, 0);
            CheckPortEInput(false, "PE3 reads low after the disabled comparator releases the pad");
            CheckPads(false, false, "the disabled comparator no longer drives the pads high");
            portE.OnGPIO(3, true);
            CheckPortEInput(true, "PE3 reads an external high after the comparator releases the pad");
            CheckPads(false, false, "external input does not enable output drive on PE3");
            bus.WriteDoubleWord(portEPin3, 1 << 8);
            CheckPads(false, true, "selecting GPIO drives PE3 from the retained GPIO output latch");
            Console.WriteLine("ACMP pad routing and mux handoff verified");

            void CheckPads(bool expectedPA4, bool expectedPE3, string description)
            {
                var pa4High = portA.IsDrivingHigh(4);
                var pe3High = portE.IsDrivingHigh(3);
                if(pa4High != expectedPA4 || pe3High != expectedPE3)
                {
                    throw new RecoverableException($"{description}: PA4={pa4High} and PE3={pe3High}");
                }
            }

            void CheckPortAInterrupt(bool expected, string description)
            {
                if(bus.ReadDoubleWord(gpioAInterruptFlags) != (expected ? pa4 : 0) || portA.IRQ.IsSet != expected)
                {
                    throw new RecoverableException(description);
                }
            }

            void CheckPortEInput(bool expected, string description)
            {
                if(((bus.ReadDoubleWord(gpioEInput) & pe3) != 0) != expected)
                {
                    throw new RecoverableException(description);
                }
            }
        }

        public static void CheckYuntuACMPEdgeSelection(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(TMUComparatorTriggerSource, 63);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, 0x104);
            bus.WriteDoubleWord(InterruptEnable, 1);
            adc.SetSample(0, 0x900);
            const uint triggeredComparison = PositiveInputPin | TriggerMode | Enable;
            bus.WriteDoubleWord(Control, RisingEdgeSelect | triggeredComparison);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);

            RunFor(84);
            bus.WriteDoubleWord(Control, FallingEdgeSelect | triggeredComparison);
            RunFor(249);
            CheckStatus(bus, comparator, 0, false, "triggered sample still qualifies one ns before its original deadline");
            const uint autoDisableHardBlock = 1 << 21;
            var controlWithAutoDisable = FallingEdgeSelect | triggeredComparison | autoDisableHardBlock;
            bus.WriteDoubleWord(Control, controlWithAutoDisable);
            if(bus.ReadDoubleWord(Control) != controlWithAutoDisable)
            {
                throw new RecoverableException("AUTODIS remains writable in trigger mode");
            }
            CheckStatus(bus, comparator, 0, false, "AUTODIS does not publish a pending trigger sample ahead of its deadline");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, false, "AUTODIS outside one-shot preserves the trigger sample and falling IRQ selection");
            bus.WriteDoubleWord(Control, RisingEdgeSelect | triggeredComparison);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "IRQ follows the selected latched edge");

            const uint channel0Mismatch = 1 << 16, channel0High = 1 << 24;
            bus.WriteDoubleWord(InterruptEnable, 1 | (1u << 16));
            bus.WriteDoubleWord(Continuous, 0x01020105); // CH0, one-shot, SMP=1, PER=2.
            CheckStatus(bus, comparator, Output | RisingFlag, true, "enabling continuous mode preserves the pending edge IRQ");
            RunFor(84);
            CheckStatus(bus, comparator, channel0High | channel0Mismatch | Output | RisingFlag, true, "the scan adds its mismatch to the pending edge");
            bus.WriteDoubleWord(Status, channel0Mismatch);
            CheckStatus(bus, comparator, channel0High | Output | RisingFlag, true, "acknowledging the mismatch leaves the edge IRQ asserted");
            bus.WriteDoubleWord(Status, RisingFlag);
            CheckStatus(bus, comparator, channel0High | Output, false, "acknowledging the edge clears the remaining IRQ source");

            bus.WriteDoubleWord(Continuous, 0);
            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Filter, 0);
            comparator.SetReferenceMillivolts(4096, 4096); // Each ADC input code represents 1 mV.
            CheckHysteresis(0, 15);
            CheckHysteresis(1, 26);
            CheckHysteresis(2, 41);
            Console.WriteLine("ACMP edge selection checks passed");

            void CheckHysteresis(uint level, uint millivolts)
            {
                const uint dacThreshold = 2048, offset = 1 << 18;
                var configuration = Enable | PositiveInputPin | (level << 16) | RisingEdgeSelect | FallingEdgeSelect;
                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, RisingFlag | FallingFlag);
                adc.SetSample(0, dacThreshold - 100);
                bus.WriteDoubleWord(Control, configuration);
                adc.SetSample(0, dacThreshold + 1);
                CheckStatus(bus, comparator, Output | RisingFlag, true, $"level {level} with OFFSET=0 rises at the DAC threshold");
                bus.WriteDoubleWord(Status, RisingFlag);
                adc.SetSample(0, dacThreshold - millivolts + 1);
                CheckStatus(bus, comparator, Output, false, $"level {level} holds the high output within the falling hysteresis");
                adc.SetSample(0, dacThreshold - millivolts - 1);
                CheckStatus(bus, comparator, FallingFlag, true, $"level {level} falls beyond the typical hysteresis");
                bus.WriteDoubleWord(Status, FallingFlag);

                bus.WriteDoubleWord(Control, configuration | offset);
                adc.SetSample(0, dacThreshold + millivolts - 1);
                CheckStatus(bus, comparator, 0, false, $"level {level} with OFFSET=1 also applies hysteresis on rising inputs");
                adc.SetSample(0, dacThreshold + millivolts + 1);
                CheckStatus(bus, comparator, Output | RisingFlag, true, $"level {level} rises beyond the typical hysteresis");
            }
        }

        public static void CheckYuntuACMPGuestInterruptTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = vectors + 0x1000, marker = vectors + 0x2000;
            const uint comparison = RisingEdgeSelect | PositiveInputPin | Enable, oneSampleOfTwelveCycles = 0x10c;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Dac, 0x8001);
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, comparison);
            CheckStatus(bus, comparator, Output | RisingFlag, false, "the first rising edge is latched while masked");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(marker, 0);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // Unmask and acknowledge the pending edge, then restart the comparator with a 1 us filter.
            cpu.AssembleBlock(entry, $@"
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movs r1, #1
movs r2, #{RisingFlag}
str r1, [r0, #{InterruptEnable - Control}]
movs r1, #0
str r2, [r0, #{Status - Control}]
str r1, [r0]
movw r1, #{oneSampleOfTwelveCycles}
str r1, [r0, #{Filter - Control}]
ldr r1, ={comparison}
ldr r3, [r0, #{Status - Control}]
str r1, [r0]
movw r4, #{marker & 0xffff}
movt r4, #{marker >> 16}
movs r5, #1
.rept 5
nop
.endr
str r5, [r4]
adds r5, #1
str r5, [r4]
ldr r6, [r0, #{Status - Control}]
b .");
            var edges = new List<(bool Level, ulong Time)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            uint markerAtRisingEdge = 0;
            void RecordEdge(bool level)
            {
                edges.Add((level, machine.ClockSource.CurrentValue.Ticks - start));
                if(level)
                {
                    markerAtRisingEdge = bus.ReadDoubleWord(marker);
                }
            }
            comparator.IRQ.AddStateChangedHook(RecordEdge);
            try
            {
                cpu.IsHalted = false;
                RunFor(5_000);
            }
            finally
            {
                cpu.IsHalted = true;
                comparator.IRQ.RemoveStateChangedHook(RecordEdge);
            }

            // At 10 MIPS the stores have 4, 6 and 12 preceding instructions. SIRC runs at 12 MHz.
            if(edges.Count != 3 || edges[0] != (true, 400UL) || edges[1] != (false, 600UL) || edges[2] != (true, 2200UL))
            {
                throw new RecoverableException($"Expected ACMP IRQ41 high at 400 ns, low at 600 ns and high at 2200 ns, observed {string.Join(", ", edges)}");
            }
            // The SRAM stores at 2100 and 2300 ns straddle the deadline without intervening MMIO.
            var finalMarker = bus.ReadDoubleWord(marker);
            if(markerAtRisingEdge != 1 || finalMarker != 2)
            {
                throw new RecoverableException($"Expected SRAM marker 1 at the filtered IRQ and 2 afterwards, observed {markerAtRisingEdge} and {finalMarker}");
            }
            var before = cpu.GetRegister(3).RawValue;
            var after = cpu.GetRegister(6).RawValue;
            if(before != 0 || after != (Output | RisingFlag))
            {
                throw new RecoverableException($"Expected guest ACMP STS 0 before restart and 3 after filtering, observed 0x{before:x} and 0x{after:x}");
            }
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the restarted filter qualifies the second rising edge");
            Console.WriteLine("ACMP guest interrupt timing checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuACMPFilterSampling(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            const uint fircDividedByFour = 0x00030101, directPadOutput = 1 << 20;
            const uint gpioAClockControl = 0x4007d1ac, portAPin4 = 0x40012010;
            const uint fourSamplesOf240Cycles = 0x4f0;
            bus.WriteDoubleWord(ClockControl, fircDividedByFour);
            bus.WriteDoubleWord(gpioAClockControl, 1);
            bus.WriteDoubleWord(portAPin4, 4 << 8);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, fourSamplesOf240Cycles);
            bus.WriteDoubleWord(InterruptEnable, 1);
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(Control, directPadOutput | RisingEdgeSelect | FallingEdgeSelect | PositiveInputPin | Enable);

            RunFor(9000);
            adc.SetSample(0, 0x900);
            CheckPad(true);
            RunFor(30999);
            CheckStatus(bus, comparator, 0, false, "only three high samples qualify by 39999 ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the fourth high sample arrives at 40000 ns");

            RunFor(1000);
            adc.SetSample(0, 0x700);
            CheckPad(false);
            bus.WriteDoubleWord(Status, RisingFlag);
            RunFor(38999);
            CheckStatus(bus, comparator, Output, false, "only three low samples qualify by 79999 ns");
            RunFor(1);
            CheckStatus(bus, comparator, FallingFlag, true, "the fourth low sample arrives at 80000 ns");

            bus.WriteDoubleWord(Status, FallingFlag);
            RunFor(15000);
            adc.SetSample(0, 0x900);
            CheckPad(true);
            RunFor(32000);
            CheckStatus(bus, comparator, 0, false, "the same 32 us pulse spans only three samples at a different phase");
            adc.SetSample(0, 0x700);
            CheckPad(false);
            RunFor(3000);
            CheckStatus(bus, comparator, 0, false, "the following low sample clears the qualification count");

            RunFor(9000);
            adc.SetSample(0, 0x900);
            RunFor(2000);
            adc.SetSample(0, 0x700);
            RunFor(2000);
            adc.SetSample(0, 0x900);
            RunFor(26999);
            CheckStatus(bus, comparator, 0, false, "three high samples have qualified around an inter-sample glitch");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "an inter-sample glitch does not reset qualification");
            Console.WriteLine("ACMP periodic filter sampling checks passed");

            void CheckPad(bool expected)
            {
                if(portA.IsDrivingHigh(4) != expected)
                {
                    throw new RecoverableException($"PA4 direct comparator output should be {expected}");
                }
            }
        }

        public static void CheckYuntuACMPContinuousPhase(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1 << 16);
            bus.WriteDoubleWord(Continuous, 0x01020301);
            adc.SetSample(0, 0x700);
            adc.SetSample(1, 0x900);
            const uint continuousComparison = PositiveInputPin | Enable;
            bus.WriteDoubleWord(Control, continuousComparison);

            RunFor(166);
            CheckStatus(bus, comparator, 0, false, "first channel remains selected before two cycles");
            RunFor(1);
            CheckStatus(bus, comparator, 0x100, false, "second channel selected after two cycles");
            RunFor(33);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled & ~Enable);
            RunFor(1000);
            CheckStatus(bus, comparator, 0x100, false, "clock gate pauses the second channel's sample");
            bus.WriteDoubleWord(Control, RisingEdgeSelect | continuousComparison);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(49);
            CheckStatus(bus, comparator, 0x100, false, "second channel remains unsampled after 249 active ns");
            RunFor(1);
            CheckStatus(bus, comparator, 0x02020101, true, "second channel is sampled after 250 active ns");

            bus.WriteDoubleWord(Status, 1 << 17);
            RunFor(83);
            CheckStatus(bus, comparator, 0x02000101, false, "clearing the mismatch flag leaves the result intact");
            RunFor(1);
            CheckStatus(bus, comparator, 0x02000001, false, "channel zero selected while the previous output is retained");
            RunFor(82);
            CheckStatus(bus, comparator, 0x02000001, false, "channel zero waits for its scheduled sampling position");
            RunFor(1);
            CheckStatus(bus, comparator, 0x02000000, false, "channel zero returns the output low");

            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Continuous, 0x01020101);
            bus.WriteDoubleWord(Control, continuousComparison);
            RunFor(200);
            CheckOutput(comparator, false, false, "low input does not raise an interrupt in the single-channel loop");
            adc.SetSample(0, 0x900);
            RunFor(49);
            CheckOutput(comparator, false, false, "single-channel loop waits until its next sample");
            RunFor(1);
            CheckStatus(bus, comparator, 0x01010001, true, "single-channel loop preserves phase after input changes", 0x01ff0701);
            Console.WriteLine("ACMP continuous sampling phase checks passed");
        }

        public static void CheckYuntuACMPContinuousPolarity(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            const uint invert = 1 << 19, symmetricHysteresis = 1 << 18, hysteresisLevel = 1 << 16;
            const uint channel0Mismatch = 1 << 16, channel0Result = 1 << 24;
            const uint control = PositiveInputPin | Enable | symmetricHysteresis | hysteresisLevel;
            const uint threshold = 2048;
            comparator.SetReferenceMillivolts(4096, 4096);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1 << 16);
            bus.WriteDoubleWord(Continuous, 0x01020101);
            comparator.SetSample(0, threshold - 100);
            bus.WriteDoubleWord(Control, control);
            RunFor(1000);
            CheckStatus(bus, comparator, 0, false, "input below the deadband drives the comparator low");

            comparator.SetSample(0, threshold - 1);
            bus.WriteDoubleWord(Control, control | invert);
            RunFor(1000);
            CheckStatus(bus, comparator, channel0Result | channel0Mismatch | Output, true,
                "inverting the output preserves the low comparator state within the deadband");

            comparator.SetSample(0, threshold + 100);
            bus.WriteDoubleWord(Status, channel0Mismatch);
            RunFor(1000);
            CheckStatus(bus, comparator, 0, false, "input above the deadband drives the inverted output low");

            comparator.SetSample(0, threshold + 1);
            bus.WriteDoubleWord(Control, control);
            RunFor(1000);
            CheckStatus(bus, comparator, channel0Result | channel0Mismatch | Output, true,
                "restoring the output polarity preserves the high comparator state within the deadband");
            Console.WriteLine("ACMP continuous output polarity checks passed");
        }

        public static void CheckYuntuACMPFilterClockGate(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint threeSamplesOfThreeCycles = 0x303;
            const uint gatedClock = SIRCDividedByNine & ~Enable;
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, threeSamplesOfThreeCycles);
            bus.WriteDoubleWord(InterruptEnable, 1);
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | Enable);

            RunFor(333);
            bus.WriteDoubleWord(ClockControl, gatedClock);
            adc.SetSample(0, 0x900);
            RunFor(10000);
            CheckStatus(bus, comparator, 0, false, "a transition with the clock gated cannot generate a filtered edge");
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            RunFor(1917);
            CheckStatus(bus, comparator, 0, false, "only one sample has qualified at 2250 active ns");

            RunFor(101);
            bus.WriteDoubleWord(ClockControl, gatedClock);
            adc.SetSample(0, 0x700);
            RunFor(4000);
            adc.SetSample(0, 0x900);
            RunFor(6000);
            CheckStatus(bus, comparator, 0, false, "the paused filter does not sample an input change");
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);

            RunFor(4398);
            CheckStatus(bus, comparator, 0, false, "the third sample is still pending at 6749 active ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the third sample qualifies at 6750 active ns");

            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | Enable);
            RunFor(2250); // The first high sample qualifies with SIRC divided by nine.
            CheckStatus(bus, comparator, 0, false, "one filtered sample cannot change the output");
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | DirectSIRC | Enable);
            RunFor(499);
            CheckStatus(bus, comparator, 0, false, "the clock switch leaves the last direct SIRC sample pending");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the clock switch preserves the sample already qualified");

            CheckReplacementAtExpiry(pauseClock: false);
            CheckReplacementAtExpiry(pauseClock: true);
            machine.Reset();
            CheckGuestClockGate(machine);
            Console.WriteLine("ACMP periodic filter clock gate checks passed");

            void CheckReplacementAtExpiry(bool pauseClock)
            {
                var integration = (YuntuChipIntegration)machine["sysbus.cim"];
                const uint threeSircCycles = 0x103, sixSircCycles = 0x106;
                const uint twelveFastBusCycles = (12u << 1) | Enable;
                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, RisingFlag);
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Filter, threeSircCycles);
                bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | Enable);

                // CIM's earlier clock entry expires at 250 ns, on the same tick as the ACMP sample.
                integration.SoftwareTrigger.AddStateChangedHook(ReplaceFilter);
                try
                {
                    bus.WriteDoubleWord(CIMSoftwareTrigger, twelveFastBusCycles);
                    RunFor(250);
                    CheckStatus(bus, comparator, 0, false, "the old expiry cannot qualify the replacement filter");
                    if(pauseClock)
                    {
                        RunFor(500);
                        CheckStatus(bus, comparator, 0, false, "the replacement stays pending while its clock is gated");
                        bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                    }
                    RunFor(499);
                    CheckStatus(bus, comparator, 0, false, "the replacement filter still needs its sixth clock cycle");
                    RunFor(1);
                    CheckStatus(bus, comparator, Output | RisingFlag, true, "the replacement qualifies at its own deadline");
                }
                finally
                {
                    integration.SoftwareTrigger.RemoveStateChangedHook(ReplaceFilter);
                }

                void ReplaceFilter(bool high)
                {
                    if(high)
                    {
                        return;
                    }
                    if(pauseClock)
                    {
                        bus.WriteDoubleWord(ClockControl, SIRCEnabled & ~Enable);
                    }
                    bus.WriteDoubleWord(Filter, sixSircCycles);
                }
            }
        }

        private static void CheckGuestClockGate(IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const uint faultStatus = 0xe000ed28, unread = 0xa5;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, Enable);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, 0x104);
            bus.WriteDoubleWord(InterruptEnable, 1);
            comparator.SetSample(0, 0x700);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | DirectSIRC | Enable);
            bus.WriteDoubleWord(ClockControl, 0);
            comparator.SetSample(0, 0x900);
            RunFor(334);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "direct SIRC clocks the comparator while its bus gate is closed");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            bus.WriteDoubleWord(results, 0);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.AssembleBlock(entry, $@"
ldr r0, ={Status}
ldr r2, ={results}
ldr r3, ={ClockControl}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{RisingFlag}
str.n r1, [r0]
movs r1, #{Enable}
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #8]
movs r1, #{RisingFlag}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #12]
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

            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(50_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            if(bus.ReadDoubleWord(results) != 2)
            {
                throw new RecoverableException($"The closed ACMP bus gate should cause two faults, got {bus.ReadDoubleWord(results)}");
            }
            foreach(var record in new[] { results + 16, results + 32 })
            {
                if(bus.ReadDoubleWord(record) != 3 || (bus.ReadDoubleWord(record + 4) & 0xff00) != 0x8200
                    || bus.ReadDoubleWord(record + 8) != Status)
                {
                    throw new RecoverableException("A closed-gate ACMP_STS access should raise a precise BusFault with BFAR set");
                }
            }
            if(bus.ReadDoubleWord(results + 4) != unread || bus.ReadDoubleWord(results + 8) != (Output | RisingFlag)
                || bus.ReadDoubleWord(results + 12) != Output)
            {
                throw new RecoverableException("Reopening only the ACMP bus gate should expose the retained edge and allow W1C");
            }
            CheckStatus(bus, comparator, Output, false, "acknowledging the retained rising edge clears the IRQ");
        }

        public static void CheckYuntuACMPExactIPCClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint sircDividedByFour = 0x00030201;
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, 0x101);
            bus.WriteDoubleWord(InterruptEnable, 1);
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | Enable);
            RunFor(749);
            CheckStatus(bus, comparator, 0, false, "a filter cycle is still pending at 749 ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the filtered edge qualifies after nine SIRC cycles");

            bus.WriteDoubleWord(Control, FallingEdgeSelect | PositiveInputPin | Enable);
            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(Filter, 0x10104);
            adc.SetSample(0, 0x700);
            RunFor(83);
            CheckStatus(bus, comparator, Output, false, "bus-clock filtering waits for its fourth cycle");
            RunFor(1);
            CheckStatus(bus, comparator, FallingFlag, true, "the filter can use the 48 MHz bus clock independently");

            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine | 2);
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1 << 16);
            bus.WriteDoubleWord(Continuous, 0x01020101); // CH0, SMP=1, PER=2, loop.
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, PositiveInputPin | Enable);
            RunFor(749);
            CheckStatus(bus, comparator, 0, false, "the first continuous sample waits for its specified position");
            RunFor(1);
            CheckStatus(bus, comparator, 0x01010001, true, "the single-channel loop samples at 750 ns");

            RunFor(270);
            adc.SetSample(0, 0x700);
            RunFor(33);
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine & ~Enable);
            RunFor(1000);
            CheckStatus(bus, comparator, 0x01010001, true, "the clock gate pauses the pending sample");
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            RunFor(1196);
            CheckStatus(bus, comparator, 0x01010001, true, "the quiescent loop has not sampled at 2249 active ns");
            RunFor(1);
            CheckStatus(bus, comparator, 0x00010000, true, "the quiescent loop samples at 2250 active ns");

            RunFor(250);
            bus.WriteDoubleWord(ClockControl, sircDividedByFour);
            adc.SetSample(0, 0x900);
            RunFor(666);
            CheckStatus(bus, comparator, 0x00010000, true, "the next sample waits two cycles after changing the divider");
            RunFor(1);
            CheckStatus(bus, comparator, 0x01010001, true, "changing the divider retains the remaining whole cycles");
            Console.WriteLine("ACMP exact IPC clock checks passed");
        }

        public static void CheckYuntuACMPTriggerAndWindowRoutes(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint sircDividedByTwelve = 0x000b0201;
            const uint busSynchronizedRoute = 0x101, functionalSynchronizedRoute = 0x201, reservedRoute = 0x301;
            const uint tmuLow = 0, tmuHigh = 1, tmuSoftwareTrigger = 63;
            const uint bothEdges = RisingEdgeSelect | FallingEdgeSelect;
            const uint edgeFlags = RisingFlag | FallingFlag;
            const uint comparisonControl = bothEdges | PositiveInputPin | Enable;
            bus.WriteDoubleWord(ClockControl, sircDividedByTwelve);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(TMUComparatorTriggerSource, tmuSoftwareTrigger);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparisonControl | TriggerMode);

            adc.SetSample(0, 0x900);
            CheckStatus(bus, comparator, 0, false, "a high input waits for the direct trigger");
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the direct CIM trigger samples immediately");
            RunFor(2000);
            bus.WriteDoubleWord(Status, edgeFlags);
            adc.SetSample(0, 0x700);
            CheckStatus(bus, comparator, Output, false, "the falling input holds the result between triggers");

            bus.WriteDoubleWord(CIMControl, functionalSynchronizedRoute);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(900);
            CheckStatus(bus, comparator, Output, false, "the functional clock synchronizer holds the previous result before one cycle");
            RunFor(200);
            CheckStatus(bus, comparator, FallingFlag, true, "the functional clock synchronizer delivers the trigger after one cycle");
            RunFor(2000);
            bus.WriteDoubleWord(Status, edgeFlags);

            bus.WriteDoubleWord(CIMControl, reservedRoute);
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(2000);
            CheckStatus(bus, comparator, 0, false, "the reserved route does not deliver triggers");

            bus.WriteDoubleWord(CIMControl, busSynchronizedRoute);
            bus.WriteDoubleWord(Control, comparisonControl | WindowMode);
            bus.WriteDoubleWord(TMUComparatorTriggerSource, tmuHigh);
            CheckStatus(bus, comparator, 0, false, "the window stays closed before the bus clock synchronizes the trigger");
            RunFor(1000);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the bus clock opens the window and samples the high input");
            bus.WriteDoubleWord(TMUComparatorTriggerSource, tmuLow);
            RunFor(1000);
            bus.WriteDoubleWord(Status, edgeFlags);
            adc.SetSample(0, 0x700);
            CheckStatus(bus, comparator, Output, false, "a closed window holds the previous result");
            bus.WriteDoubleWord(TMUComparatorTriggerSource, tmuHigh);
            RunFor(1000);
            CheckStatus(bus, comparator, FallingFlag, true, "reopening the window samples the low input");

            bus.WriteDoubleWord(Status, edgeFlags);
            bus.WriteDoubleWord(Filter, 0x104);
            adc.SetSample(0, 0x900);
            RunFor(3900);
            CheckStatus(bus, comparator, 0, false, "the open window still waits for the filter period");
            RunFor(200);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the open window produces a filtered rising edge");
            Console.WriteLine("ACMP trigger and window checks passed");
        }

        public static void CheckYuntuACMPFractionalPLLFunctionalClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            const uint clockStatus = 0x4007c008, pllControl = 0x4007c020;
            const uint pllLocked = 1 << 5, fircFractionalPll = 0x00180a11, pllDividedBySix = 0x00050501;
            const uint functionalSync = 0x201, comparisonControl = PositiveInputPin | Enable;
            const uint channel0Result = 1 << 24, channel0Mismatch = 1 << 16;
            bus.WriteDoubleWord(pllControl, fircFractionalPll);
            RunFor(620_000);
            if((bus.ReadDoubleWord(clockStatus) & pllLocked) == 0)
            {
                throw new RecoverableException("The FIRC-derived PLL did not lock");
            }

            // The 1,200,000,000/11 Hz PLL divided by six gives an exact 55 ns ACMP cycle.
            bus.WriteDoubleWord(ClockControl, pllDividedBySix);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(TMUComparatorTriggerSource, 63);
            bus.WriteDoubleWord(CIMControl, functionalSync);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            comparator.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, comparisonControl | RisingEdgeSelect | TriggerMode);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(54);
            CheckStatus(bus, comparator, 0, false, "the functional trigger is still pending at 54 ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the functional trigger reaches the comparator at 55 ns");
            RunFor(55);

            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(Filter, 0x102);
            bus.WriteDoubleWord(Control, comparisonControl | RisingEdgeSelect);
            RunFor(109);
            CheckStatus(bus, comparator, 0, false, "the functional filter is still pending at 109 ns");
            bus.WriteDoubleWord(ClockControl, pllDividedBySix & ~Enable);
            RunFor(1000);
            CheckStatus(bus, comparator, 0, false, "the IPC gate pauses the functional filter");
            bus.WriteDoubleWord(ClockControl, pllDividedBySix);
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "two functional filter cycles qualify the output at 110 active ns");

            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(InterruptEnable, 1 << 16);
            bus.WriteDoubleWord(Continuous, 0x01020105); // CH0, one-shot, SMP=1, PER=2.
            bus.WriteDoubleWord(Control, comparisonControl);
            RunFor(54);
            CheckStatus(bus, comparator, 0, false, "the continuous comparison is still pending at 54 ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | channel0Result | channel0Mismatch, true, "continuous sampling records CH0 at 55 ns");
            Console.WriteLine("ACMP fractional PLL functional clock checks passed");
        }

        public static void CheckYuntuCIMControlTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = vectors + 0x1000;
            const uint reserved = 0x301, functionalSync = 0x201, direct = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var cim = (YuntuChipIntegration)machine["sysbus.cim"];
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            bus.WriteDoubleWord(CIMControl, reserved);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            comparator.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | TriggerMode | Enable);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(TMUComparatorTriggerSource, 1);
            CheckStatus(bus, comparator, 0, false, "the reserved CIM route blocks the high TMU input");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // The direct route delivers the high input before the 750 ns synchronizer can finish.
            cpu.AssembleBlock(entry, $@"
movw r0, #{CIMControl & 0xffff}
movt r0, #{CIMControl >> 16}
movw r1, #{functionalSync}
str r1, [r0]
str r1, [r0]
ldr r2, [r0]
movs r1, #{direct}
str r1, [r0]
ldr r3, [r0]
b .");
            var changes = new List<(uint Route, ulong Time, bool Output)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordRoute() => changes.Add((cim.ACMPTriggerSelect, machine.ClockSource.CurrentValue.Ticks - start, comparator.Output.IsSet));
            cim.ACMPTriggerRouteChanged += RecordRoute;
            try
            {
                cpu.IsHalted = false;
                RunFor(2_000);
            }
            finally
            {
                cpu.IsHalted = true;
                cim.ACMPTriggerRouteChanged -= RecordRoute;
            }
            if(changes.Count != 2 || changes[0] != (2u, 300UL, false) || changes[1] != (0u, 700UL, true))
            {
                throw new RecoverableException($"Expected only synchronized at 300 ns and direct at 700 ns, observed {string.Join(", ", changes)}");
            }
            var first = cpu.GetRegister(2).RawValue;
            var second = cpu.GetRegister(3).RawValue;
            if(first != functionalSync || second != direct)
            {
                throw new RecoverableException($"Guest read CIM CTRL 0x{first:x} and 0x{second:x} after the route changes");
            }
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the direct CIM route samples the high input");
            Console.WriteLine("CIM control timing checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuACMPGuestTriggerClock(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = vectors + 0x1000, markers = vectors + 0x2000;
            const uint functionalSync = 0x201, triggered = RisingEdgeSelect | PositiveInputPin | TriggerMode | Enable;
            const uint direct = triggered | DirectSIRC;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            bus.WriteDoubleWord(CIMControl, functionalSync);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            comparator.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, triggered);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(markers, 0);
            bus.WriteDoubleWord(markers + 4, 0);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // The CTRL write at 400 ns replaces the pending 750 ns deadline with one direct SIRC cycle.
            cpu.AssembleBlock(entry, $@"
ldr r0, ={Control}
ldr r1, ={direct}
ldr r2, ={markers}
str r1, [r2]
str r1, [r0]
str r1, [r2, #4]
b .");
            comparator.OnGPIO(0, true);
            CheckStatus(bus, comparator, 0, false, "the functional synchronizer holds the trigger before the clock switch");
            var start = machine.ClockSource.CurrentValue.Ticks;
            ulong? raisedAt = null;
            uint earlyStore = 0, lateStore = 0;
            void ObserveIRQ(bool high)
            {
                if(high && !raisedAt.HasValue)
                {
                    raisedAt = machine.ClockSource.CurrentValue.Ticks - start;
                    earlyStore = bus.ReadDoubleWord(markers);
                    lateStore = bus.ReadDoubleWord(markers + 4);
                }
            }
            comparator.IRQ.AddStateChangedHook(ObserveIRQ);
            try
            {
                cpu.IsHalted = false;
                RunFor(2_000);
            }
            finally
            {
                cpu.IsHalted = true;
                comparator.IRQ.RemoveStateChangedHook(ObserveIRQ);
            }
            // The 12 MHz edge rounds up to 84 ns, before the next CPU instruction at 500 ns.
            if(raisedAt != 484 || earlyStore != direct || lateStore != 0)
            {
                throw new RecoverableException($"Expected IRQ41 at 484 ns between SRAM stores, observed {raisedAt} ns with 0x{earlyStore:x} and 0x{lateStore:x}");
            }
            if(bus.ReadDoubleWord(markers + 4) != direct)
            {
                throw new RecoverableException("The SRAM store after the synchronized trigger did not complete");
            }
            CheckStatus(bus, comparator, Output | RisingFlag, true, "the pending trigger samples the high input on direct SIRC");
            Console.WriteLine("ACMP guest trigger clock checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuACMPFunctionalTriggerClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(TMUComparatorTriggerSource, 63);
            bus.WriteDoubleWord(CIMControl, 0x201);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            adc.SetSample(0, 0x900);
            const uint triggeredComparison = PositiveInputPin | TriggerMode | Enable;
            bus.WriteDoubleWord(Control, RisingEdgeSelect | FallingEdgeSelect | triggeredComparison);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(249);
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine & ~Enable);
            RunFor(1000);
            CheckStatus(bus, comparator, 0, false, "the gate suspends the trigger synchronizer");
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            RunFor(500);
            CheckStatus(bus, comparator, 0, false, "the short pulse is still pending at 749 active ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "one functional cycle delivers the pulse at 750 active ns");
            bus.WriteDoubleWord(Status, RisingFlag);

            adc.SetSample(0, 0x700);
            RunFor(750);
            CheckStatus(bus, comparator, Output, false, "the falling input level is synchronized without sampling");
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(749);
            CheckStatus(bus, comparator, Output, false, "the second pulse is still pending before the next deadline");
            RunFor(1);
            CheckStatus(bus, comparator, FallingFlag, true, "the next synchronized pulse samples the new input");

            const uint edgeInterrupts = RisingEdgeSelect | FallingEdgeSelect;
            const uint gatedClock = SIRCDividedByNine & ~Enable;
            bus.WriteDoubleWord(CIMControl, 1); // Direct route from the TMU, without a synchronizer.
            comparator.OnGPIO(0, false);
            bus.WriteDoubleWord(Status, FallingFlag);
            bus.WriteDoubleWord(ClockControl, gatedClock);
            adc.SetSample(0, 0x900);
            comparator.OnGPIO(0, true);
            CheckStatus(bus, comparator, 0, false, "a direct trigger cannot capture with the functional clock gated");
            comparator.OnGPIO(0, false);
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            CheckStatus(bus, comparator, 0, false, "a completed pulse on the direct route is not replayed");
            comparator.OnGPIO(0, true);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "a new direct trigger captures after the functional clock resumes");
            comparator.OnGPIO(0, false);

            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(ClockControl, gatedClock);
            bus.WriteDoubleWord(Control, edgeInterrupts | PositiveInputPin | WindowMode | Enable);
            comparator.OnGPIO(0, true);
            CheckStatus(bus, comparator, 0, false, "opening a window with the clock gated leaves the output unchanged");
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "an open window can sample when the clock resumes");
            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(ClockControl, gatedClock);
            adc.SetSample(0, 0x700);
            CheckStatus(bus, comparator, Output, false, "a change inside an open window cannot qualify with the clock gated");
            comparator.OnGPIO(0, false);
            bus.WriteDoubleWord(ClockControl, SIRCDividedByNine);
            CheckStatus(bus, comparator, Output, false, "a closed window retains the last clocked result");

            bus.WriteDoubleWord(ClockControl, gatedClock);
            bus.WriteDoubleWord(Control, edgeInterrupts | PositiveInputPin | Enable);
            CheckStatus(bus, comparator, FallingFlag, true, "common mode can still raise an interrupt with the clock gated");
            Console.WriteLine("ACMP functional trigger clock checks passed");
        }

        public static void CheckYuntuACMPStandbyTrigger(this IMachine machine)
        {
            const uint fastBusSync = 1 << 8, functionalSync = 2 << 8;
            CheckTrigger(fastBusSync, wakes: false);
            machine.Reset();
            CheckTrigger(functionalSync, wakes: true);
            Console.WriteLine("ACMP wakes from Standby through the retained TMU trigger");

            void CheckTrigger(uint synchronization, bool wakes)
            {
                const uint vectors = 0x20000000, thread = 0x20000400, handler = 0x20000500, result = 0x20000600;
                const int triggerPin = 5, acmpIRQ = 41, acmpException = 16 + acmpIRQ, tmuACMPOutput = 28;
                const uint pctrlPB5 = 0x40013014, pb5TMUInput = 6 << 8, tmuInput0 = 2;
                var bus = machine.SystemBus;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                var gpio = (YuntuGPIO)machine["sysbus.gpiob"];
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                var comparator = (YuntuACMP)machine["sysbus.acmp0"];

                cpu.IsHalted = true;
                gpio.OnGPIO(triggerPin, false);
                bus.WriteDoubleWord(0x4007e00c, 3); // PCU.CTRL selects Standby on deep WFI.
                bus.WriteDoubleWord(0x4007c010, 2); // Retain FIRC in DeepSleep only.
                bus.WriteDoubleWord(0x4007c014, 5); // Enable SIRC and retain it in Standby.
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(TMUClockControl, 1);
                bus.WriteDoubleWord(pctrlPB5, pb5TMUInput);
                bus.WriteDoubleWord(TMUComparatorTriggerSource, tmuInput0);
                bus.WriteDoubleWord(CIMControl, synchronization);
                comparator.SetSample(0, 0x900);
                bus.WriteDoubleWord(Dac, 0x8001);
                bus.WriteDoubleWord(InterruptEnable, 1);
                bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | DirectSIRC | TriggerMode | Enable);

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, thread | 1);
                bus.WriteDoubleWord(vectors + acmpException * sizeof(uint), handler | 1);
                bus.WriteDoubleWord(result, 0);
                bus.WriteDoubleWord(result + 4, 0);
                bus.WriteDoubleWord(result + 8, 0);
                // A self-branch would put portable TLib back to sleep after the handler returns.
                cpu.AssembleBlock(thread, $@"
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
dsb sy
isb sy
wfi
ldr r0, ={result}
movs r1, #1
str r1, [r0]
resumed:
nop
b.n resumed
");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={Status}
ldr r1, [r0]
ldr r2, ={result}
str r1, [r2, #4]
mrs r3, IPSR
str r3, [r2, #8]
str r1, [r0]
bx lr
");
                bus.WriteDoubleWord(0xe000e104, 1u << (acmpIRQ % 32));
                cpu.VectorTableOffset = vectors;

                var resets = 0;
                void CountReset(IMachine _) => resets++;
                machine.MachineReset += CountReset;
                try
                {
                    cpu.IsHalted = false;
                    // Close the first CPU time grant so the PCU can commit the WFI state.
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                    RunFor(80_000);
                    if(!InStandby() || scu.SourceFrequency(2) != 12_000_000 || tmu.Connections[tmuACMPOutput].IsSet)
                    {
                        throw new RecoverableException($"Expected Standby with SIRC and a low TMU input (PC {cpu.PC}, " +
                            $"sleep {nvic.InDeepSleep.IsSet}, bus {scu.FastBusFrequency}, FIRC {scu.SourceFrequency(1)}, " +
                            $"SIRC {scu.SourceFrequency(2)}, TMU {tmu.Connections[tmuACMPOutput].IsSet}).");
                    }

                    gpio.OnGPIO(triggerPin, true);
                    if(!tmu.Connections[tmuACMPOutput].IsSet)
                    {
                        throw new RecoverableException("PB5 did not reach the ACMP input through TMU in Standby.");
                    }
                    RunFor(83);
                    CheckStatus(bus, comparator, 0, false, "the trigger is still unsynchronized after 83 ns");
                    if(wakes)
                    {
                        RunFor(1);
                        if(!comparator.Output.IsSet || (!comparator.IRQ.IsSet && bus.ReadDoubleWord(result + 4) != (Output | RisingFlag)))
                        {
                            throw new RecoverableException("The functional synchronizer did not capture after one SIRC cycle.");
                        }
                    }
                    RunFor(20_000);
                    if(wakes)
                    {
                        if(nvic.InDeepSleep.IsSet || scu.FastBusFrequency == 0 || resets != 0 || bus.ReadDoubleWord(result) != 1
                            || bus.ReadDoubleWord(result + 4) != (Output | RisingFlag) || bus.ReadDoubleWord(result + 8) != acmpException)
                        {
                            throw new RecoverableException($"ACMP wake at PC {cpu.PC}: sleep={nvic.InDeepSleep.IsSet}, " +
                                $"bus={scu.FastBusFrequency}, resets={resets}, resumed={bus.ReadDoubleWord(result)}, " +
                                $"STS=0x{bus.ReadDoubleWord(result + 4):x}, IPSR={bus.ReadDoubleWord(result + 8)}");
                        }
                        CheckStatus(bus, comparator, Output, false, "the ACMP handler clears the rising flag");
                    }
                    else
                    {
                        CheckStatus(bus, comparator, 0, false, "the stopped bus cannot qualify the TMU trigger in Standby");
                        if(!InStandby() || resets != 0 || bus.ReadDoubleWord(result) != 0)
                        {
                            throw new RecoverableException("The bus-synchronized trigger must leave the core in Standby.");
                        }
                    }
                }
                finally
                {
                    cpu.IsHalted = true;
                    machine.MachineReset -= CountReset;
                }

                bool InStandby() => nvic.InDeepSleep.IsSet && !scu.IsPowerDown
                    && scu.FastBusFrequency == 0 && scu.SourceFrequency(1) == 0;
            }
        }

        public static void CheckYuntuACMPBusClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint clockDividers = 0x4007c004, coreAndBusDividedBySix = 0x00050501;
            const uint twoBusSamples = 0x10201;
            const uint adcClock = 0x4007d100, adcBase = 0x40040000, tmuADCTrigger = 0x4004800c;
            const uint adcEmpty = 0x40, adcEndOfSequence = 8, adcSequenceFlags = adcEmpty | adcEndOfSequence;
            bus.WriteDoubleWord(clockDividers, coreAndBusDividedBySix);
            bus.WriteDoubleWord(adcClock, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(tmuADCTrigger, 14); // ACMP0 output.
            bus.WriteDoubleWord(TMUComparatorTriggerSource, 63);
            bus.WriteDoubleWord(CIMControl, 0x10101); // Synchronize both destinations to the bus.
            bus.WriteDoubleWord(adcBase + 0xc, 0x800);
            bus.WriteDoubleWord(adcBase + 0x10, 12);
            bus.WriteDoubleWord(adcBase + 0x14, 1);
            bus.WriteByte(adcBase + 0x2c, 3);
            adc.SetSample(3, 0x523);
            bus.WriteDoubleWord(adcBase + 8, 5);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | TriggerMode | Enable);
            RunFor(2000);

            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(374);
            CheckStatus(bus, comparator, 0, false, "bus trigger is still pending at 374 ns");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "one divided bus cycle delivers the trigger at 375 ns");
            // The ADC uses another bus cycle and then 15 functional cycles at 12 MHz.
            RunFor(1624);
            if((bus.ReadDoubleWord(adcBase) & adcSequenceFlags) != adcEmpty)
            {
                throw new RecoverableException("ADC result arrived before 2000 ns");
            }
            RunFor(1);
            if((bus.ReadDoubleWord(adcBase) & adcSequenceFlags) != adcEndOfSequence
                || bus.ReadDoubleWord(adcBase + 0x4c) != 0x30523)
            {
                throw new RecoverableException("ACMP output did not deliver the expected ADC result at 2000 ns");
            }

            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(Filter, twoBusSamples);
            bus.WriteDoubleWord(Control, FallingEdgeSelect | PositiveInputPin | Enable);
            adc.SetSample(0, 0x700);
            RunFor(749);
            CheckStatus(bus, comparator, Output, false, "the second filter sample is still pending at 749 ns");
            RunFor(1);
            CheckStatus(bus, comparator, FallingFlag, true, "two divided bus cycles qualify the edge at 750 ns");
            Console.WriteLine("ACMP exact bus clock checks passed");
        }

        public static void CheckYuntuACMPSharedPadSelection(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint pa0Mux = 0x40012000, pc2Mux = 0x40014008;
            adc.SetPadSample(0, 0x900);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | FallingEdgeSelect | PositiveInputPin | Enable);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "ACMP0 IN0 sees the ADC pad stimulus on PA0");

            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(pa0Mux, 1 << 8);
            CheckStatus(bus, comparator, FallingFlag, true, "selecting GPIO disconnects the modeled PA0 stimulus");
            bus.WriteDoubleWord(Status, FallingFlag);
            adc.SetPadSample(0, 0x901);
            CheckStatus(bus, comparator, 0, false, "updating a disconnected pad leaves the comparator low");
            bus.WriteDoubleWord(pa0Mux, 0);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "ALT0 reconnects the stored stimulus");

            bus.WriteDoubleWord(Status, RisingFlag);
            bus.WriteDoubleWord(pa0Mux, 1 << 8);
            bus.WriteDoubleWord(Status, FallingFlag);
            adc.SetSample(0, 0x901);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "direct injection bypasses PA0 selection");

            adc.SetPadSample(10, 0x960);
            bus.WriteDoubleWord(Mux, 5); // ACMP0 IN5 and ADC0 SE10 share PC2.
            bus.WriteDoubleWord(Status, RisingFlag);
            CheckStatus(bus, comparator, Output, false, "ACMP0 IN5 sees the second shared pad");
            bus.WriteDoubleWord(pc2Mux, 5 << 8);
            CheckStatus(bus, comparator, FallingFlag, true, "changing the PC2 function updates its comparator input");
            Console.WriteLine("ACMP shared pad selection checks passed");
        }

        public static void CheckYuntuACMPDedicatedPadSelection(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var dedicated = new[]
            {
                (Channel: 2, Address: 0x40014010u, DigitalFunction: 1u, Name: "PC4"),
                (Channel: 3, Address: 0x40016020u, DigitalFunction: 1u, Name: "PE8"),
                (Channel: 6, Address: 0x4001501cu, DigitalFunction: 5u, Name: "PD7"),
                (Channel: 7, Address: 0x40015018u, DigitalFunction: 5u, Name: "PD6")
            };
            const uint edgeFlags = RisingFlag | FallingFlag;
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | FallingEdgeSelect | PositiveInputPin | Enable);
            foreach(var pad in dedicated)
            {
                bus.WriteDoubleWord(Mux, (uint)pad.Channel);
                bus.WriteDoubleWord(Status, edgeFlags);
                comparator.SetPadSample(pad.Channel, 0x900);
                CheckStatus(bus, comparator, Output | RisingFlag, true, $"{pad.Name} drives its ACMP input in ALT0");
                bus.WriteDoubleWord(Status, RisingFlag);
                bus.WriteDoubleWord(pad.Address, pad.DigitalFunction << 8);
                CheckStatus(bus, comparator, FallingFlag, true, $"{pad.Name} disconnects when selecting its digital function");
                bus.WriteDoubleWord(Status, FallingFlag);

                comparator.SetPadSample(pad.Channel, 0x901);
                CheckStatus(bus, comparator, 0, false, $"disconnected {pad.Name} retains its source without driving the input");
                bus.WriteDoubleWord(pad.Address, 0);
                CheckStatus(bus, comparator, Output | RisingFlag, true, $"ALT0 restores the stored stimulus on {pad.Name}");
                bus.WriteDoubleWord(Status, RisingFlag);
                bus.WriteDoubleWord(pad.Address, pad.DigitalFunction << 8);
                bus.WriteDoubleWord(Status, FallingFlag);
                comparator.SetSample(pad.Channel, 0x901);
                CheckStatus(bus, comparator, Output | RisingFlag, true, $"direct injection reaches the input associated with {pad.Name}");
            }

            comparator.SetPadSample(0, 0x900);
            bus.WriteDoubleWord(Mux, 0);
            bus.WriteDoubleWord(Status, edgeFlags);
            CheckStatus(bus, comparator, Output, false, "the same API accepts a pad shared with ADC0");
            bus.WriteDoubleWord(0x40012000, 1 << 8);
            CheckStatus(bus, comparator, FallingFlag, true, "PA0 continues using the shared mux route");
            Console.WriteLine("ACMP dedicated pad selection checks passed");
        }

        public static void CheckYuntuACMPOneShotAutoDisable(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint autoDisable = 1 << 21, scanControl = PositiveInputPin | Enable;
            const uint channel0Mismatch = 1 << 16, channel1Mismatch = 1 << 17, continuousInterrupt = 1 << 16;

            void Arm(uint option, uint interruptMask)
            {
                bus.WriteDoubleWord(ClockControl, SIRCEnabled | 2);
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Dac, 0x8001);
                bus.WriteDoubleWord(InterruptEnable, interruptMask);
                bus.WriteDoubleWord(Continuous, 0x01020305); // CH0/CH1, one-shot, SMP=1, PER=2.
                bus.WriteDoubleWord(Control, option | scanControl);
            }

            adc.SetSample(0, 0x900);
            adc.SetSample(1, 0x900);
            Arm(autoDisable, continuousInterrupt);
            RunFor(83);
            CheckStatus(bus, comparator, 0, false, "the first comparison is pending at 83 ns");
            RunFor(1);
            CheckStatus(bus, comparator, 0x01010001, true, "the first mismatch raises the continuous IRQ");
            RunFor(500);
            CheckStatus(bus, comparator, 0x01010001, true, "AUTODIS prevents the second analog comparison");
            bus.WriteDoubleWord(Status, channel0Mismatch);
            adc.SetSample(1, 0xa00);
            RunFor(500);
            CheckStatus(bus, comparator, 0x01000001, false, "acknowledging the mismatch leaves the one-shot stopped");

            bus.WriteDoubleWord(Control, autoDisable | scanControl | DirectSIRC);
            RunFor(500);
            CheckStatus(bus, comparator, 0x01000001, false, "changing the clock source does not rearm a stopped one-shot");

            bus.WriteDoubleWord(Control, 0);
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(Control, autoDisable | scanControl);
            RunFor(249);
            CheckStatus(bus, comparator, 0x00000100, false, "a matching channel allows an explicitly rearmed scan to continue");
            RunFor(1);
            CheckStatus(bus, comparator, 0x02020101, true, "the later mismatch interrupts the rearmed scan");

            adc.SetSample(0, 0x900);
            Arm(autoDisable, 0);
            RunFor(250);
            CheckStatus(bus, comparator, 0x03030101, false, "masked mismatches complete the one-shot without an IRQ");

            Arm(autoDisable, 0);
            RunFor(84);
            CheckStatus(bus, comparator, 0x01010001, false, "the first mismatch latches before continuous interrupts are enabled");
            bus.WriteDoubleWord(InterruptEnable, continuousInterrupt);
            CheckStatus(bus, comparator, 0x01010001, true, "unmasking the first mismatch raises its IRQ");
            RunFor(500);
            CheckStatus(bus, comparator, 0x01010001, true, "AUTODIS also stops the scan when an existing mismatch raises the IRQ");
            bus.WriteDoubleWord(Status, channel0Mismatch);
            RunFor(500);
            CheckStatus(bus, comparator, 0x01000001, false, "acknowledging the unmasked interrupt leaves the one-shot stopped");

            adc.SetSample(0, 0x700);
            Arm(0, continuousInterrupt);
            RunFor(249);
            CheckStatus(bus, comparator, 0x00000100, false, "CH1 is selected before its first comparison");
            bus.WriteDoubleWord(Control, autoDisable | scanControl);
            CheckStatus(bus, comparator, 0x00000100, false, "setting AUTODIS preserves the selected channel");
            RunFor(1);
            CheckStatus(bus, comparator, 0x02020101, true, "CH1 raises its mismatch IRQ at the original deadline");
            bus.WriteDoubleWord(Status, channel1Mismatch);
            bus.WriteDoubleWord(Control, scanControl);
            adc.SetSample(0, 0x900);
            RunFor(500);
            CheckStatus(bus, comparator, 0x02000101, false, "clearing AUTODIS leaves the completed scan stopped");

            Arm(0, continuousInterrupt);
            RunFor(250);
            CheckStatus(bus, comparator, 0x03030101, true, "with AUTODIS clear the one-shot compares both channels");

            bus.WriteDoubleWord(ClockControl, SIRCEnabled | 2);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Mux, 7 << 4);
            comparator.SetSample(2, 0x700);
            comparator.SetSample(6, 0x900);
            comparator.SetSample(7, 0x900);
            const uint channel2Mismatch = 1 << 18, channel6Mismatch = 1 << 22;
            const uint channel6ExpectedHigh = 1 << 30;
            const uint negativeInputPin = 1 << 12;
            bus.WriteDoubleWord(Status, channel6ExpectedHigh);
            CheckStatus(bus, comparator, channel6ExpectedHigh, false, "STS exposes the expectation while continuous mode is disabled");
            bus.WriteDoubleWord(InterruptEnable, continuousInterrupt);
            bus.WriteDoubleWord(Continuous, 0x01024407); // CH2/CH6, one-shot, fixed positive, SMP=1, PER=2.
            bus.WriteDoubleWord(Control, negativeInputPin | Enable);
            RunFor(84);
            CheckStatus(bus, comparator, 0x04040201, true, "the fixed DAC compares above the first enabled negative input");
            RunFor(166);
            CheckStatus(bus, comparator, 0x04440600, true, "the scan skips to CH6 and compares below its input");

            bus.WriteDoubleWord(Status, channel2Mismatch | channel6ExpectedHigh);
            CheckStatus(bus, comparator, 0x04400600, true, "acknowledging CH2 leaves CH6 pending and results readable");
            bus.WriteDoubleWord(Status, channel6Mismatch);
            CheckStatus(bus, comparator, 0x04000600, false, "acknowledging CH6 lowers the IRQ");
            bus.WriteDoubleWord(Continuous, 0);
            CheckStatus(bus, comparator, channel6ExpectedHigh, false, "disabling continuous mode exposes the original expectation");
            Console.WriteLine("ACMP one-shot automatic disable checks passed");
        }

        public static void CheckYuntuACMPActivePads(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            var portD = (YuntuGPIO)machine["sysbus.gpiod"];
            const uint pinA11 = 0x4001202c, pinD16 = 0x40015040, activeFunction = 5u << 8;
            const uint autoDisable = 1u << 21, continuousInterrupt = 1u << 16;
            const uint comparatorEnabled = PositiveInputPin | Enable;

            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(pinA11, activeFunction);
            bus.WriteDoubleWord(pinD16, activeFunction);
            CheckActive(false, false, "ACMP is idle before module enable");
            bus.WriteDoubleWord(Dac, 0x8001);
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(Control, comparatorEnabled);
            CheckStatus(bus, comparator, 0, false, "the comparator result is low");
            CheckActive(true, true, "both pads show active while ACMP_OUT stays low");
            bus.WriteDoubleWord(pinA11, 1u << 8);
            CheckActive(false, true, "PA11 stops carrying ACMP activity after remuxing");
            bus.WriteDoubleWord(pinA11, activeFunction);

            bus.WriteDoubleWord(Control, 0);
            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(InterruptEnable, continuousInterrupt);
            bus.WriteDoubleWord(Continuous, 0x01020305);
            bus.WriteDoubleWord(Control, autoDisable | comparatorEnabled);
            RunFor(83);
            CheckActive(true, true, "AUTODIS leaves the hardware active before the first measurement");
            RunFor(1);
            CheckStatus(bus, comparator, 0x01010001, true, "the one-shot retains its result after the first mismatch");
            CheckActive(false, false, "the interrupt with AUTODIS drops both activity outputs");
            bus.WriteDoubleWord(Status, continuousInterrupt);
            CheckActive(false, false, "acknowledging the interrupt does not rearm the stopped comparison");

            bus.WriteDoubleWord(Control, 0);
            bus.WriteDoubleWord(Control, comparatorEnabled);
            RunFor(334);
            CheckActive(true, true, "the one-shot does not turn off the hard block with AUTODIS clear");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled | 2);
            CheckActive(false, false, "IPC reset drops both activity outputs");
            Console.WriteLine("ACMP activity pad checks passed");

            void CheckActive(bool pa11, bool pd16, string description)
            {
                if(portA.IsDrivingHigh(11) != pa11 || portD.IsDrivingHigh(16) != pd16)
                {
                    throw new RecoverableException($"{description}: expected PA11={pa11} and PD16={pd16}, "
                        + $"got PA11={portA.IsDrivingHigh(11)} and PD16={portD.IsDrivingHigh(16)}");
                }
            }
        }

        public static void CheckYuntuACMPDMARequest(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint dmaControl = 0x40043010, comparatorEnabled = PositiveInputPin | Enable;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, 0x104); // One sample every four SIRC cycles.
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(dmaControl, 1);
            bus.WriteDoubleWord(Control, comparatorEnabled | RisingEdgeSelect);
            adc.SetSample(0, 0x900);
            RunFor(333);
            CheckDMA(false, "DMA stays low until the filtered rising edge qualifies");
            RunFor(1);
            CheckStatus(bus, comparator, Output | RisingFlag, false, "the qualified edge sets OUTPF with IE clear");
            CheckDMA(true, "DMACR can request DMA with the comparator IRQ masked");

            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparatorEnabled | RisingEdgeSelect | FallingEdgeSelect);
            CheckStatus(bus, comparator, Output | RisingFlag, true, "selecting both edges still allows interrupts");
            CheckDMA(false, "both-edge selection does not generate DMA requests");

            bus.WriteDoubleWord(Control, comparatorEnabled | FallingEdgeSelect);
            CheckDMA(false, "OUTPF does not request DMA with falling selected");
            adc.SetSample(0, 0x700);
            RunFor(334);
            CheckStatus(bus, comparator, RisingFlag | FallingFlag, true, "the falling edge latches OUTNF");
            CheckDMA(true, "the falling edge asserts the DMA request");
            bus.WriteDoubleWord(Status, RisingFlag);
            CheckDMA(true, "clearing OUTPF preserves a request for OUTNF");
            bus.WriteDoubleWord(dmaControl, 0);
            CheckDMA(false, "clearing DMACR.EN masks the request");
            bus.WriteDoubleWord(dmaControl, 1);
            CheckDMA(true, "DMACR.EN exposes the still-pending falling edge");
            bus.WriteDoubleWord(Status, FallingFlag);
            CheckDMA(false, "W1C on OUTNF deasserts the request");

            adc.SetSample(0, 0x900);
            bus.WriteDoubleWord(Control, comparatorEnabled | RisingEdgeSelect);
            RunFor(334);
            CheckDMA(true, "another selected edge can request DMA after acknowledgement");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled | 2);
            CheckDMA(false, "IPC reset clears the DMA request");
            Console.WriteLine("ACMP DMA edge checks passed");

            void CheckDMA(bool expected, string description)
            {
                if(comparator.DMARequest.IsSet != expected)
                {
                    throw new RecoverableException($"{description}: expected DMA request {expected}, got {comparator.DMARequest.IsSet}");
                }
            }
        }

        public static void CheckYuntuACMPIPCReset(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            const uint gpioAClockControl = 0x4007d1ac, portAPin4 = 0x40012010;
            const uint softwareReset = 2, dmaControl = Control + 0x10;
            const uint comparisonControl = RisingEdgeSelect | PositiveInputPin | DirectSIRC | Enable;
            const uint twoSamplesOfFourCycles = 0x204;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(gpioAClockControl, 1);
            bus.WriteDoubleWord(portAPin4, 4 << 8);
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparisonControl);
            adc.SetSample(0, 0x900);
            CheckRisingOutput(true, "a high analog input drives the output, IRQ, and PA4 before reset");

            bus.WriteDoubleWord(ClockControl, SIRCEnabled | softwareReset);
            CheckRisingOutput(false, "asserting reset clears the output, IRQ, and PA4 drive");
            adc.SetSample(0, 0x700);
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, twoSamplesOfFourCycles);
            bus.WriteDoubleWord(dmaControl, 1);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparisonControl);
            adc.SetSample(0, 0x900);
            RunFor(1000);
            CheckRisingOutput(false, "held reset prevents comparison with a direct SIRC clock");
            foreach(var register in new[] { Control, Dac, Filter, dmaControl, InterruptEnable })
            {
                if(bus.ReadDoubleWord(register) != 0)
                {
                    throw new RecoverableException($"Held reset did not preserve the default at 0x{register:x}");
                }
            }

            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(1000);
            CheckStatus(bus, comparator, 0, false, "releasing reset leaves the comparator disabled");
            bus.WriteDoubleWord(Dac, 0x8001);
            bus.WriteDoubleWord(Filter, twoSamplesOfFourCycles);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(Control, comparisonControl);
            RunFor(666);
            CheckRisingOutput(false, "the retained input is still qualifying one ns before eight SIRC cycles");
            RunFor(1);
            CheckRisingOutput(true, "the retained input qualifies after eight SIRC cycles");
            Console.WriteLine("ACMP IPC reset checks passed");

            void CheckRisingOutput(bool expected, string description)
            {
                CheckStatus(bus, comparator, expected ? Output | RisingFlag : 0, expected, description);
                if(portA.IsDrivingHigh(4) != expected)
                {
                    throw new RecoverableException($"{description}: expected PA4 high {expected}");
                }
            }
        }

        public static void CheckYuntuACMPPowerDownWake(this IMachine machine)
        {
            const uint sircControl = 0x4007c014, sircRetained = 0xf;
            const uint wkuModuleEnable = 0x40062028, wkuPinFlags = 0x40062020, acmpWakeEnable = 1 << 3;
            const uint scanChannel0 = 0x01020101, continuousInterrupt = 1 << 16;
            const uint channel0Flag = 1 << 16, channel0Result = 1 << 24;
            const uint mismatch = Output | channel0Flag | channel0Result;
            var bus = machine.SystemBus;
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var reset = (YuntuResetController)machine["sysbus.rcu"];

            EnterPowerDown(0, continuousInterrupt);
            comparator.SetSample(0, 0x900);
            RunFor(2000);
            CheckStatus(bus, comparator, 0, false, "the IPC-selected clock cannot sample during PowerDown", mismatch);
            if(!power.IsPowerDown)
            {
                throw new RecoverableException("An IPC-clocked ACMP did not stay in PowerDown.");
            }
            power.OnGPIO(0, false);

            EnterPowerDown(DirectSIRC, 0);
            comparator.SetSample(0, 0x900);
            RunFor(2000);
            CheckStatus(bus, comparator, mismatch, false, "retained SIRC samples with the continuous IRQ masked", mismatch);
            if(!power.IsPowerDown)
            {
                throw new RecoverableException("A masked ACMP channel mismatch did not stay in PowerDown.");
            }
            power.OnGPIO(0, false);

            EnterPowerDown(DirectSIRC, continuousInterrupt);
            comparator.SetSample(0, 0x900);
            RunFor(20_000);
            if(power.IsPowerDown || !reset.WasPowerDownWake || bus.ReadDoubleWord(wkuPinFlags) != 0
                || (bus.ReadDoubleWord(Status) & mismatch) != mismatch)
            {
                throw new RecoverableException("The ACMP module wake did not preserve its channel 0 mismatch through reset.");
            }
            bus.WriteDoubleWord(Status, channel0Flag);
            CheckStatus(bus, comparator, Output | channel0Result, false, "acknowledging the retained mismatch lowers the IRQ", mismatch);
            Console.WriteLine("ACMP PowerDown wake retains the channel mismatch");

            void EnterPowerDown(uint clockSelect, uint interruptMask)
            {
                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Continuous, 0);
                bus.WriteDoubleWord(Status, channel0Flag);
                bus.WriteDoubleWord(sircControl, sircRetained);
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Dac, 0x8001);
                bus.WriteDoubleWord(InterruptEnable, interruptMask);
                bus.WriteDoubleWord(Continuous, scanChannel0);
                bus.WriteDoubleWord(wkuModuleEnable, acmpWakeEnable);
                comparator.SetSample(0, 0x700);
                bus.WriteDoubleWord(Control, clockSelect | PositiveInputPin | Enable);
                RunFor(2000);
                CheckStatus(bus, comparator, 0, false, "the input initially matches the channel expectation", mismatch);
                power.WriteDoubleWord(0xc, 1);
                power.OnGPIO(0, true);
                if(!power.IsPowerDown)
                {
                    throw new RecoverableException("The ACMP wake check did not enter PowerDown.");
                }
            }
        }

        public static void CheckYuntuACMPCommonPowerDownWake(this IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000;
            const ulong sircControl = 0x4007c014, sxoscControl = 0x4007c01c, powerControl = 0x4007e00c;
            const ulong wkuModuleEnable = 0x40062028, wkuPinFlags = 0x40062020, pa0Mux = 0x40012000;
            const uint sircActiveEnable = 1, acmpWakeEnable = 1u << 3, halfScaleDac = 0x8001;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var comparator = (YuntuACMP)machine["sysbus.acmp0"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var previousResetStatus = rcu.ReadDoubleWord(0);

            Environment.ExitCode = 1;
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.AssembleBlock(entry, "ldr r0, =0xe000ed10\nmovs r1, #4\nstr r1, [r0]\nwfi\nb .");
            cpu.VectorTableOffset = vectors;
            cpu.PC = entry | 1;
            cpu.SP = stack;
            bus.WriteDoubleWord(powerControl, 1);
            bus.WriteDoubleWord(sircControl, sircActiveEnable);
            bus.WriteDoubleWord(sxoscControl, 0);
            bus.WriteDoubleWord(pa0Mux, 0);
            bus.WriteDoubleWord(ClockControl, 1);
            bus.WriteDoubleWord(Dac, halfScaleDac);
            bus.WriteDoubleWord(Filter, 0);
            bus.WriteDoubleWord(InterruptEnable, 1);
            bus.WriteDoubleWord(wkuModuleEnable, acmpWakeEnable);
            comparator.SetPadSample(0, 0x700);
            bus.WriteDoubleWord(Control, RisingEdgeSelect | PositiveInputPin | Enable);
            CheckStatus(bus, comparator, 0, false, "PA0 starts below the DAC threshold in common mode");

            var resets = 0;
            void ObserveReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            machine.MachineReset += ObserveReset;
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                RunFor(80_000);
                if(!pcu.IsPowerDown || resets != 0 || scu.SourceFrequency(2) != 0 || scu.SourceFrequency(4) != 0)
                {
                    throw new RecoverableException("Guest WFI must enter PowerDown with both SIRC and SXOSC off.");
                }
                CheckStatus(bus, comparator, 0, false, "ACMP has no pending interrupt before the analog transition");

                comparator.SetPadSample(0, 0x900);
                RunFor(20_000);
                if(resets != 1 || pcu.IsPowerDown || !rcu.WasPowerDownWake || rcu.ReadDoubleWord(0) != previousResetStatus
                    || bus.ReadDoubleWord(wkuPinFlags) != 0)
                {
                    throw new RecoverableException("The common-mode ACMP edge must cause one internal WKU wake reset.");
                }
                CheckStatus(bus, comparator, Output | RisingFlag, true, "the wake reset preserves the common-mode rising edge");
                bus.WriteDoubleWord(Status, RisingFlag);
                CheckStatus(bus, comparator, Output, false, "W1C acknowledges the rising edge while the analog input stays high");
            }
            finally
            {
                cpu.IsHalted = true;
                machine.MachineReset -= ObserveReset;
            }
            Console.WriteLine("ACMP common-mode edge wakes PowerDown with SIRC and SXOSC off");
            Environment.ExitCode = 0;
        }

        private static void CheckStatus(IBusController bus, YuntuACMP comparator, uint expected, bool irq,
            string description, uint mask = uint.MaxValue)
        {
            var status = bus.ReadDoubleWord(Status) & mask;
            if(status != expected)
            {
                throw new RecoverableException($"{description}: expected STS 0x{expected:x}, got 0x{status:x}");
            }
            CheckOutput(comparator, (expected & Output) != 0, irq, description);
        }

        private static void CheckOutput(YuntuACMP comparator, bool output, bool irq, string description)
        {
            if(comparator.Output.IsSet != output || comparator.IRQ.IsSet != irq)
            {
                throw new RecoverableException($"{description}: expected output {output} and IRQ {irq}, "
                    + $"got {comparator.Output.IsSet} and {comparator.IRQ.IsSet}");
            }
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private const uint Control = 0x40043000, Dac = Control + 4, Mux = Control + 8, Filter = Control + 0xc;
        private const uint Status = Control + 0x18, InterruptEnable = Control + 0x1c, Continuous = Control + 0x20;
        private const uint ClockControl = 0x4007d10c, TMUClockControl = 0x4007d120;
        private const uint TMUComparatorTriggerSource = 0x4004801c, CIMControl = 0x4007b000, CIMSoftwareTrigger = 0x4007b014;
        private const uint SIRCEnabled = 0x201, SIRCDividedByNine = 0x00080201;
        private const uint Enable = 1, TriggerMode = 1 << 4, WindowMode = 2 << 4;
        private const uint DirectSIRC = 1 << 6, PositiveInputPin = 1 << 8;
        private const uint RisingEdgeSelect = 1 << 28, FallingEdgeSelect = 2 << 28;
        private const uint Output = 1, RisingFlag = 1 << 1, FallingFlag = 1 << 2;
    }
}
