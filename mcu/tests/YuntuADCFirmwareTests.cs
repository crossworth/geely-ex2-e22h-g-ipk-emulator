using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuADCFirmwareTests
    {
        public static void CheckYuntuOriginalThermistor(this IMachine machine, bool bankB)
        {
            var (bank, scheduler, sensorRecord, _, _) = FirmwareAddresses(bankB);
            var temperature = sensorRecord + 2;
            var resistance = sensorRecord + 0xc;
            const int referenceChannel = 6, thermistorChannel = 7, temperatureOffset = 40;
            const uint nominalReference = 0xc00, nominalThermistor = 0x600;
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var reachedScheduler = false;
            cpu.AddHook(scheduler, ObserveScheduler);
            try
            {
                SetSamples(nominalReference, nominalThermistor);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                AwaitTemperature(10_000, 26, "Nominal thermistor input");
                Expect(reachedScheduler, $"Original bank {bank} reached the FreeRTOS scheduler");

                SetSamples(0, 0);
                AwaitTemperature(0, 86, "Zero-reference thermistor input");

                SetSamples(nominalReference, nominalThermistor);
                AwaitTemperature(10_000, 26, "Restored nominal thermistor input");
            }
            finally
            {
                cpu.IsHalted = true;
                cpu.RemoveHook(scheduler, ObserveScheduler);
            }

            Console.WriteLine($"Original bank {bank} thermistor follows ADC0 channels 6 and 7");
            Environment.ExitCode = 0;

            void ObserveScheduler(ICpuSupportingGdb _, ulong __) => reachedScheduler = true;

            void SetSamples(uint reference, uint thermistor)
            {
                adc.SetPadSample(referenceChannel, reference);
                adc.SetPadSample(thermistorChannel, thermistor);
            }

            void AwaitTemperature(uint expectedResistance, int expectedTemperature, string condition)
            {
                const ulong stepMilliseconds = 100, budgetMilliseconds = 5_000;
                for(var elapsed = 0UL; elapsed <= budgetMilliseconds; elapsed += stepMilliseconds)
                {
                    if(bus.ReadDoubleWord(resistance) == expectedResistance
                        && bus.ReadByte(temperature) == expectedTemperature + temperatureOffset)
                    {
                        return;
                    }
                    if(elapsed < budgetMilliseconds)
                    {
                        RunForMilliseconds(stepMilliseconds);
                    }
                }
                throw new RecoverableException($"{condition}: expected {expectedResistance} ohms and {expectedTemperature} C, "
                    + $"got {bus.ReadDoubleWord(resistance)} ohms and {bus.ReadByte(temperature) - temperatureOffset} C");
            }
        }

        public static void CheckYuntuOriginalSupply(this IMachine machine, bool bankB)
        {
            var (bank, scheduler, _, supplySample, stateRecord) = FirmwareAddresses(bankB);
            var stableState = stateRecord + 2;
            var pendingState = stateRecord + 3;
            const int supplyChannel = 9;
            const uint nominalCode = 0x900, lowCode = 0x580;
            const ushort nominalSample = 12724, lowSample = 7853;
            // Adjacent ADC codes bracketing this firmware's low threshold and recovery hysteresis.
            const uint enterLowCode = 0x62e, holdNormalCode = 0x62f, holdLowCode = 0x68a, recoverCode = 0x68b;
            const ushort enterLowSample = 8799, holdNormalSample = 8805, holdLowSample = 9299, recoverSample = 9305;
            const ulong sampleBudgetMilliseconds = 1_000;
            const byte normal = 2, low = 1;
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var reachedScheduler = false;
            cpu.AddHook(scheduler, ObserveScheduler);
            try
            {
                adc.SetPadSample(supplyChannel, nominalCode);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunForMilliseconds(500);
                Expect(reachedScheduler, $"Original bank {bank} reached the FreeRTOS scheduler");
                AwaitStableSample(nominalSample, normal, 2_500, "Nominal supply input");

                adc.SetPadSample(supplyChannel, holdNormalCode);
                AwaitStableSample(holdNormalSample, normal, sampleBudgetMilliseconds, "Code immediately above low entry");

                adc.SetPadSample(supplyChannel, enterLowCode);
                RunForMilliseconds(1_500);
                Expect(bus.ReadWord(supplySample) == enterLowSample && bus.ReadByte(pendingState) == low
                    && bus.ReadByte(stableState) == normal,
                    $"Code immediately below low entry is pending during debounce ({ReadSupplyState()})");
                AwaitStableSample(enterLowSample, low, 1_000, "Low entry after debounce");

                adc.SetPadSample(supplyChannel, lowCode);
                AwaitStableSample(lowSample, low, sampleBudgetMilliseconds, "Low supply input");

                adc.SetPadSample(supplyChannel, holdLowCode);
                AwaitStableSample(holdLowSample, low, sampleBudgetMilliseconds, "Code immediately below recovery");

                adc.SetPadSample(supplyChannel, recoverCode);
                AwaitStableSample(recoverSample, normal, 2_500, "Code immediately above recovery after debounce");
            }
            finally
            {
                cpu.IsHalted = true;
                cpu.RemoveHook(scheduler, ObserveScheduler);
            }

            Console.WriteLine($"Original bank {bank} supply evaluator tracks ADC0 channel 9 and debounces its state");
            Environment.ExitCode = 0;

            void ObserveScheduler(ICpuSupportingGdb _, ulong __) => reachedScheduler = true;

            void AwaitStableSample(ushort expectedSample, byte expectedState, ulong budgetMilliseconds, string condition)
            {
                const ulong stepMilliseconds = 100;
                for(var elapsed = 0UL; elapsed <= budgetMilliseconds; elapsed += stepMilliseconds)
                {
                    if(bus.ReadWord(supplySample) == expectedSample && bus.ReadByte(pendingState) == expectedState
                        && bus.ReadByte(stableState) == expectedState)
                    {
                        return;
                    }
                    if(elapsed < budgetMilliseconds)
                    {
                        RunForMilliseconds(stepMilliseconds);
                    }
                }
                throw new RecoverableException($"{condition}: expected sample {expectedSample} and state {expectedState}, got {ReadSupplyState()}");
            }

            string ReadSupplyState()
                => $"sample {bus.ReadWord(supplySample)}, pending {bus.ReadByte(pendingState)}, stable {bus.ReadByte(stableState)}";
        }

        private static (string Bank, uint Scheduler, ulong SensorRecord, ulong SupplySample, ulong StateRecord)
            FirmwareAddresses(bool bankB) => bankB
                ? ("B", 0x51220u, 0x1fff752cUL, 0x1fff4660UL, 0x1fff4670UL)
                : ("A", 0x52484u, 0x1fff753cUL, 0x1fff4670UL, 0x1fff4680UL);

        private static void RunForMilliseconds(ulong milliseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(milliseconds * 1_000_000));

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }
    }
}
