using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuPCTRLTests
    {
        public static void CheckYuntuPCTRLGuestMuxDrive(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20001000;
            const uint gpioA = 0x40011000, pinControlA = 0x40012000, gpioClock = 0x4007d044;
            const uint pin = 4, pinMask = 1u << (int)pin, pinConfiguration = pinControlA + 4 * pin;
            const uint gpioMux = 1 << 8;
            const int instructionsBeforeWrite = 41, cpuMips = 10;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var port = (YuntuGPIO)machine["sysbus.gpioa"];

            bus.WriteDoubleWord(gpioClock, 1);
            bus.WriteDoubleWord(pinConfiguration, 0);
            bus.WriteDoubleWord(gpioA + 0x04, pinMask); // PSOR preloads the GPIO latch.
            bus.WriteDoubleWord(gpioA + 0x14, pinMask); // POER enables output once GPIO is selected.
            if(port.IsDrivingHigh((int)pin))
            {
                throw new RecoverableException("The high GPIO latch is disconnected in PCTRL ALT0");
            }

            var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);
            var lastPrefixInstruction = native ? "nop" : "b.n select_gpio";
            cpu.AssembleBlock(entry, $@"
movw r0, #{pinConfiguration & 0xffff}
movt r0, #{pinConfiguration >> 16}
movw r1, #{gpioMux}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
select_gpio:
str r1, [r0]
wfi
b .");
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = cpuMips;

            ulong? entryTime = null, driveTime = null;
            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                entryTime ??= machine.ClockSource.CurrentValue.Ticks;
            }
            void RecordDrive(uint levels)
            {
                if((levels & pinMask) != 0)
                {
                    driveTime ??= machine.ClockSource.CurrentValue.Ticks;
                }
            }

            cpu.AddHook(entry, RecordEntry);
            port.OutputsChanged += RecordDrive;
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20));
            }
            finally
            {
                cpu.IsHalted = true;
                port.OutputsChanged -= RecordDrive;
                cpu.RemoveHook(entry, RecordEntry);
            }

            const uint expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
            var driveDelay = driveTime - entryTime;
            if(driveDelay != expectedDelay)
            {
                throw new RecoverableException($"Selecting ALT1 drives PA4 at the guest PCR4 store. Expected {expectedDelay} ns, got {driveDelay} ns");
            }
            if(bus.ReadDoubleWord(pinConfiguration) != gpioMux || !port.IsDrivingHigh((int)pin))
            {
                throw new RecoverableException("The selected GPIO latch continues driving PA4 after the guest PCR4 store");
            }
            Console.WriteLine("PCTRLA mux connects the PA4 output at the guest PCR4 store");
            Environment.ExitCode = 0;
        }
    }
}
