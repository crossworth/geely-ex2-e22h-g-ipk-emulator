using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuGPIOOutputTests
    {
        public static void CheckYuntuGPIOOutputRelease(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint gpio = 0x40011000, mux = 0x40012000, clock = 0x4007d044;
            const int pin = 4;
            const uint mask = 1u << pin, alt1PullUp = 0x103;
            var port = (YuntuGPIO)machine["sysbus.gpioa"];
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(clock, 1);
            bus.WriteDoubleWord(mux + 4 * pin, alt1PullUp);
            var lowChanges = 0;
            var highChanges = 0;
            void ObserveLow(uint _) => lowChanges++;
            void ObserveHigh(uint _) => highChanges++;
            port.DrivenLowChanged += ObserveLow;
            port.OutputsChanged += ObserveHigh;
            try
            {
                Check(0, 0, null);
                bus.WriteDoubleWord(gpio + 0x14, mask); // Drive the default low output latch.
                Check(1, 0, false);
                bus.WriteDoubleWord(gpio + 8, mask); // Clearing it again creates no edge.
                Check(1, 0, false);
                bus.WriteDoubleWord(gpio + 0x14, 0);
                Check(2, 0, null);
                bus.WriteDoubleWord(gpio + 4, mask);
                bus.WriteDoubleWord(gpio + 0x14, mask);
                Check(2, 1, true);
                bus.WriteDoubleWord(gpio + 8, mask);
                Check(3, 2, false);
                bus.WriteDoubleWord(clock, 3); // IPC17.SWREN releases the low driver.
                Check(4, 2, null);
            }
            finally
            {
                port.DrivenLowChanged -= ObserveLow;
                port.OutputsChanged -= ObserveHigh;
            }
            Console.WriteLine("PA4 distinguishes driven low, driven high and a released pad with pull-up");
            Environment.ExitCode = 0;

            void Check(int lows, int highs, bool? drive)
            {
                if(lowChanges != lows || highChanges != highs || port.IsDrivingLow(pin) != (drive == false)
                    || port.IsDrivingHigh(pin) != (drive == true) || ((bus.ReadDoubleWord(gpio + 0x10) & mask) != 0) != (drive != false))
                {
                    throw new RecoverableException($"Unexpected PA4 drive or pull-up, low transitions={lowChanges}, high transitions={highChanges}");
                }
            }
        }

        public static void CheckYuntuGPIOGuestLevelIRQConfiguration(this IMachine machine)
            => CheckGuestLevelIRQ(machine, enableInput: false, "GPIO unfiltered level IRQ follows guest PCR configuration");

        public static void CheckYuntuGPIOGuestInputEnable(this IMachine machine)
            => CheckGuestLevelIRQ(machine, enableInput: true, "GPIO unfiltered level IRQ follows the guest PIER write");

        private static void CheckGuestLevelIRQ(IMachine machine, bool enableInput, string success)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20001000;
            const uint gpio = 0x40011000, pinControl = 0x40012000;
            const int pin = 3, instructionsBeforeWrite = 41, cpuMips = 10;
            const uint inputEnable = gpio + 0x18, pinConfig = gpio + 0x80 + 4 * pin, flag = 1u << pin;
            const uint gpioMux = 1 << 8, highLevelInterrupt = 12;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var port = (YuntuGPIO)machine["sysbus.gpioa"];
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(0x4007d044, 1); // GPIOA bus clock.
            bus.WriteDoubleWord(pinControl + 4 * pin, gpioMux);
            port.OnGPIO(pin, true);
            if(enableInput)
            {
                bus.WriteDoubleWord(inputEnable, 0);
                bus.WriteDoubleWord(pinConfig, highLevelInterrupt);
                if((bus.ReadDoubleWord(gpio + 0x10) & flag) != 0 || port.IRQ.IsSet)
                {
                    throw new RecoverableException("The disabled input masks the high pad before enabling PIER");
                }
            }

            var assertAddress = enableInput ? inputEnable : pinConfig;
            var assertValue = enableInput ? flag : highLevelInterrupt;
            var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);
            var beforeEnable = native ? "nop" : "b.n enable_irq";
            var beforeDisable = native ? "nop" : "b.n disable_irq";
            cpu.AssembleBlock(entry, $@"
movw r0, #{assertAddress & 0xffff}
movt r0, #{assertAddress >> 16}
movs r1, #{assertValue}
movs r2, #0
movw r3, #{pinConfig & 0xffff}
movt r3, #{pinConfig >> 16}
.rept {instructionsBeforeWrite - 7}
nop
.endr
{beforeEnable}
enable_irq:
str r1, [r0]
.rept {instructionsBeforeWrite - 2}
nop
.endr
{beforeDisable}
disable_irq:
str r2, [r3]
wfi
b .");
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = cpuMips;

            ulong? entered = null, asserted = null, deasserted = null;
            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                entered ??= machine.ClockSource.CurrentValue.Ticks;
            }
            void RecordIRQ(bool level)
            {
                if(level)
                {
                    asserted ??= machine.ClockSource.CurrentValue.Ticks;
                }
                else if(asserted.HasValue)
                {
                    deasserted ??= machine.ClockSource.CurrentValue.Ticks;
                }
            }

            cpu.AddHook(entry, RecordEntry);
            port.IRQ.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20));
            }
            finally
            {
                cpu.IsHalted = true;
                port.IRQ.RemoveStateChangedHook(RecordIRQ);
                cpu.RemoveHook(entry, RecordEntry);
            }

            const uint expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
            if(asserted - entered != expectedDelay || deasserted - entered != 2 * expectedDelay)
            {
                throw new RecoverableException($"{success}. Expected {expectedDelay}/{2 * expectedDelay} ns, got {asserted - entered}/{deasserted - entered} ns");
            }
            if((bus.ReadDoubleWord(gpio + 0x10) & flag) == 0 || (bus.ReadDoubleWord(gpio + 0x1c) & flag) == 0 || port.IRQ.IsSet)
            {
                throw new RecoverableException("Disabling level detection leaves the high input and its latched flag intact");
            }
            bus.WriteDoubleWord(gpio + 0x1c, flag);
            if((bus.ReadDoubleWord(gpio + 0x1c) & flag) != 0)
            {
                throw new RecoverableException("Writing one to PIFR clears the latched level flag");
            }
            Console.WriteLine(success);
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuGPIOGuestOutputIRQ(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20001000;
            const uint gpioA = 0x40011000, pinControlA = 0x40012000, ipc = 0x4007d000;
            const uint setOutput = gpioA + 0x04, outputEnable = gpioA + 0x14, flags = gpioA + 0x1c;
            const uint pin = 11, pinMask = 1u << (int)pin, risingInterrupt = 9, gpioMux = 1 << 8;
            const int instructionsBeforeWrite = 41, instructionsBetweenWrites = 41, cpuMips = 10;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var port = (YuntuGPIO)machine["sysbus.gpioa"];
            var bus = machine.SystemBus;

            bus.WriteDoubleWord(ipc + 17 * sizeof(uint), 1);
            bus.WriteDoubleWord(ipc + 18 * sizeof(uint), 1);
            bus.WriteDoubleWord(pinControlA + 4 * pin, gpioMux);
            bus.WriteDoubleWord(outputEnable, pinMask);
            bus.WriteDoubleWord(gpioA + 0x80 + 4 * pin, risingInterrupt);

            var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);
            var lastPrefixInstruction = native ? "nop" : "b.n write_output";
            var lastAcknowledgeInstruction = native ? "nop" : "b.n acknowledge";
            cpu.AssembleBlock(entry, $@"
movw r0, #{setOutput & 0xffff}
movt r0, #{setOutput >> 16}
movw r1, #{pinMask}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
write_output:
str r1, [r0]
.rept {instructionsBetweenWrites - 2}
nop
.endr
{lastAcknowledgeInstruction}
acknowledge:
str r1, [r0, #{flags - setOutput}]
wfi
b .");
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = cpuMips;

            ulong? entryTime = null, driveTime = null, irqTime = null, acknowledgeTime = null;
            uint? flagsAtInterrupt = null;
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
            void RecordIRQ(bool level)
            {
                if(level)
                {
                    irqTime ??= machine.ClockSource.CurrentValue.Ticks;
                    flagsAtInterrupt ??= bus.ReadDoubleWord(flags);
                }
                else if(irqTime.HasValue)
                {
                    acknowledgeTime ??= machine.ClockSource.CurrentValue.Ticks;
                }
            }

            cpu.AddHook(entry, RecordEntry);
            port.OutputsChanged += RecordDrive;
            port.IRQ.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20));
            }
            finally
            {
                cpu.IsHalted = true;
                port.IRQ.RemoveStateChangedHook(RecordIRQ);
                port.OutputsChanged -= RecordDrive;
                cpu.RemoveHook(entry, RecordEntry);
            }

            const uint expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
            const uint expectedAcknowledgeDelay = 1000 * (instructionsBeforeWrite + instructionsBetweenWrites) / cpuMips;
            var driveDelay = driveTime - entryTime;
            var irqDelay = irqTime - entryTime;
            if(driveDelay != expectedDelay || irqDelay != expectedDelay)
            {
                throw new RecoverableException($"PSOR changes PA11 and its unfiltered rising IRQ at the guest STR. Expected {expectedDelay} ns, got pad {driveDelay} ns and IRQ {irqDelay} ns");
            }
            var acknowledgeDelay = acknowledgeTime - entryTime;
            if(acknowledgeDelay != expectedAcknowledgeDelay)
            {
                throw new RecoverableException($"PIFR clears the unfiltered rising IRQ at the guest STR. Expected {expectedAcknowledgeDelay} ns, got {acknowledgeDelay} ns");
            }
            if(flagsAtInterrupt != pinMask || bus.ReadDoubleWord(flags) != 0 || !port.IsDrivingHigh((int)pin) || port.IRQ.IsSet)
            {
                throw new RecoverableException("Acknowledging the edge flag leaves PA11 high and its interrupt deasserted");
            }
            Console.WriteLine("GPIO PA11 output and unfiltered IRQ follow the guest PSOR write");
            Environment.ExitCode = 0;
        }
    }
}
