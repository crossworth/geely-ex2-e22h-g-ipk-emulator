using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode
{
    public static class YuntuEFMNVRTests
    {
        public static void CheckYuntuEFMGuestStatusReads(this IMachine machine)
            => CheckGuestProgram(machine, prescaler: 24, deadline: 45_000);

        public static void CheckYuntuEFMGuestPrescalerDeadline(this IMachine machine)
            => CheckGuestProgram(machine, prescaler: 12, deadline: 32_500);

        private static void CheckGuestProgram(IMachine machine, uint prescaler, ulong deadline)
        {
            Environment.ExitCode = 1;
            const uint dataFlash = 0x00100000, program = 0x02, low = 0x76543210, high = 0xfedcba98;
            var bus = machine.SystemBus;
            var control = bus.ReadDoubleWord(Control) | Done;
            var updated = (control & ~0xff0000u) | (prescaler << 16);
            bus.WriteDoubleWord(Control, control);
            bus.WriteDoubleWord(dataFlash, low);
            bus.WriteDoubleWord(dataFlash + 4, high);
            Launch(bus, program);

            // At 10 MIPS the mirrored CTRL store lands at 20 us, leaving 50 of the 90 EFM ticks.
            // Read STS in both windows just before and after the expected completion.
            const int beforeStore = 200;
            var beforeFirstRead = (int)(deadline / 100) - 3;
            CheckGuestReads(machine, $@"
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r5, #{updated & 0xffff}
movt r5, #{updated >> 16}
.rept {beforeStore - 4}
nop
.endr
str.w r5, [r0, #{MirrorOffset}]
.rept {beforeFirstRead - beforeStore - 1}
nop
.endr
ldr.n r1, [r0, #{Status - Control}]
nop
ldr.w r2, [r0, #{Status - Control + MirrorOffset}]
nop
ldr.n r3, [r0, #{Status - Control}]
nop
ldr.w r4, [r0, #{Status - Control + MirrorOffset}]",
                deadline, firstRegister: 1,
                (deadline - 300, Status, 0), (deadline - 100, Status, 0),
                (deadline + 100, Status, Idle | Done), (deadline + 300, Status, Idle | Done));
            Equal(updated, bus.ReadDoubleWord(Control), "CTRL reflects the mirrored prescaler write");
            Equal(low, bus.ReadDoubleWord(dataFlash), "programmed DFlash low word");
            Equal(high, bus.ReadDoubleWord(dataFlash + 4), "programmed DFlash high word");
            Console.WriteLine($"Guest EFM status reads bracket DFlash completion at {deadline} ns in both windows");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEFMGuestInvalidWrites(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, dataFlash = 0x00100000, program = 0x02;
            const uint low = 0x76543210, high = 0xfedcba98;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var efm = (YuntuEFM)machine["sysbus.efm"];
            cpu.IsHalted = true;
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            bus.WriteDoubleWord(Control, bus.ReadDoubleWord(Control) | AccessError);

            // Keep the first word staged across all three rejected stores and their W1C acknowledgements.
            cpu.AssembleBlock(entry, $@"
movw r0, #{dataFlash & 0xffff}
movt r0, #{dataFlash >> 16}
movw r1, #{Status & 0xffff}
movt r1, #{Status >> 16}
movs r2, #{AccessError}
movs r3, #0xa5
movw r4, #{low & 0xffff}
movt r4, #{low >> 16}
str.n r4, [r0]
nop
strb.n r3, [r0, #1]
ldr.n r5, [r1]
str.n r2, [r1]
nop
strh.n r3, [r0, #2]
ldr.n r6, [r1]
str.w r2, [r1, #{MirrorOffset}]
nop
str.n r3, [r0, #8]
ldr.n r7, [r1]
str.n r2, [r1]
movw r4, #{high & 0xffff}
movt r4, #{high >> 16}
str.n r4, [r0, #4]
wfi");
            var edges = new List<(ulong Time, bool High)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordError(bool asserted) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, asserted));
            efm.ErrorIRQ.AddStateChangedHook(RecordError);
            try
            {
                cpu.IsHalted = false;
                RunToCompletion(3);
            }
            finally
            {
                cpu.IsHalted = true;
                efm.ErrorIRQ.RemoveStateChangedHook(RecordError);
            }

            var expected = new (ulong, bool)[]
            {
                (1_000, true), (1_200, false), (1_400, true), (1_600, false), (1_800, true), (2_000, false),
            };
            if(!edges.SequenceEqual(expected))
            {
                throw new RecoverableException($"Expected EFM error IRQ edges (ns, high) {string.Join(", ", expected)}, got {string.Join(", ", edges)}");
            }
            Equal(Idle | AccessError, (uint)cpu.GetRegister(5).RawValue, "DFlash byte store sets ACCERR");
            Equal(Idle | AccessError, (uint)cpu.GetRegister(6).RawValue, "DFlash halfword store sets ACCERR");
            Equal(Idle | AccessError, (uint)cpu.GetRegister(7).RawValue, "Noncontiguous DFlash word sets ACCERR");
            Equal(Idle, bus.ReadDoubleWord(Status), "Final W1C allows the contiguous second word");
            Launch(bus, program);
            Equal(0, bus.ReadDoubleWord(Status), "The original phrase starts programming");
            RunToCompletion(45);
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "The recovered phrase completes without error");
            Equal(low, bus.ReadDoubleWord(dataFlash), "Invalid stores preserve the staged first word");
            Equal(high, bus.ReadDoubleWord(dataFlash + 4), "Only the contiguous second word is programmed");
            Equal(uint.MaxValue, bus.ReadDoubleWord(dataFlash + 8), "The rejected word leaves the next phrase erased");
            Console.WriteLine("Guest DFlash invalid stores raise ACCERR at 1000, 1400 and 1800 ns and preserve the staged phrase");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEFMGuestNVRDataReads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint oldLow = 0xaaaaaaaa, oldHigh = 0x55555555;
            var bus = machine.SystemBus;
            var efm = (YuntuEFM)machine["sysbus.efm"];
            LoadOTP(efm, CalibrationAddress, Convert.FromHexString("1032547698BADCFE"));
            bus.WriteDoubleWord(Control, bus.ReadDoubleWord(Control) | Done);
            bus.WriteDoubleWord(NVRAddress, CalibrationAddress);
            bus.WriteDoubleWord(NVRData0, oldLow);
            bus.WriteDoubleWord(NVRData1, oldHigh);

            // Six instructions precede CMD at 600 ns. One EFM tick later both data words change together.
            CheckGuestReads(machine, $@"
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r1, #{UnlockValue & 0xffff}
movt r1, #{UnlockValue >> 16}
movs r2, #{ReadNVR}
str.w r1, [r0, #{CommandUnlock - Control}]
str.n r2, [r0, #{Command - Control}]
nop
ldr.n r3, [r0, #{NVRData0 - Control}]
nop
ldr.w r4, [r0, #{NVRData1 - Control + MirrorOffset}]
nop
ldr.w r5, [r0, #{NVRData0 - Control + MirrorOffset}]
nop
ldr.n r6, [r0, #{NVRData1 - Control}]",
                deadline: 1_100, firstRegister: 3,
                (800, NVRData0, oldLow), (1_000, NVRData1, oldHigh),
                (1_200, NVRData0, 0x76543210), (1_400, NVRData1, 0xfedcba98));
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "READ_NVR completed without errors");
            Console.WriteLine("Guest NVR data reads cross the OTP read deadline in both windows");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEFMGuestNVRTransfer(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint oldLow = 0xaaaaaaaa, oldHigh = 0x55555555;
            const ulong mirror = NVRAddress + MirrorOffset;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var efm = (YuntuEFM)machine["sysbus.efm"];
            LoadOTP(efm, CalibrationAddress, Convert.FromHexString("1032547698BADCFE"));
            bus.WriteDoubleWord(Control, bus.ReadDoubleWord(Control) | Done);
            bus.WriteDoubleWord(NVRData0, oldLow);
            bus.WriteDoubleWord(NVRData1, oldHigh);
            LaunchRead(bus, CalibrationAddress);

            var writes = new List<(long Offset, uint Value)>();
            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }

            bus.SetHookBeforePeripheralWrite<uint>(efm, RecordWrite);
            try
            {
                // Load both sides of the 500 ns READ_NVR deadline, then restore the first snapshot.
                CheckGuestReads(machine, $@"
movw r0, #{mirror & 0xffff}
movt r0, #{mirror >> 16}
mov r7, r0
mov r8, r0
ldmia.w r0!, {{r1-r3}}
nop
ldmia.w r7!, {{r4-r6}}
stmia.w r8!, {{r1-r3}}",
                    deadline: 500, firstRegister: 1,
                    (400, NVRAddress, CalibrationAddress), (400, NVRData0, oldLow), (400, NVRData1, oldHigh),
                    (600, NVRAddress, CalibrationAddress), (600, NVRData0, 0x76543210), (600, NVRData1, 0xfedcba98));
            }
            finally
            {
                bus.SetHookBeforePeripheralWrite<uint>(efm, null);
            }
            if(!writes.SequenceEqual(new (long, uint)[]
            {
                ((long)(NVRAddress - Control), CalibrationAddress),
                ((long)(NVRData0 - Control), oldLow),
                ((long)(NVRData1 - Control), oldHigh)
            }))
            {
                throw new RecoverableException($"Expected one mirrored STMIA of NVR_ADDR, DATA0 and DATA1, got {string.Join(", ", writes)}");
            }
            foreach(var register in new[] { 0, 7, 8 })
            {
                Equal((uint)mirror + 12, (uint)cpu.GetRegister(register).RawValue, $"NVR transfer writeback in R{register}");
            }
            Equal(CalibrationAddress, bus.ReadDoubleWord(NVRAddress), "Mirrored STMIA NVR address");
            Equal(oldLow, bus.ReadDoubleWord(NVRData0), "Mirrored STMIA low word");
            Equal(oldHigh, bus.ReadDoubleWord(NVRData1), "Mirrored STMIA high word");
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "READ_NVR completed without errors");
            Console.WriteLine("Guest mirrored NVR transfers load both sides of READ_NVR and restore all three words once");
            Environment.ExitCode = 0;
        }

        private static void CheckGuestReads(IMachine machine, string code, ulong deadline, int firstRegister,
            params (ulong Time, ulong Address, uint Value)[] expected)
        {
            const uint entry = 0x20001000;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var efm = (YuntuEFM)machine["sysbus.efm"];
            cpu.IsHalted = true;
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            cpu.AssembleBlock(entry, code + "\nwfi\nb .");
            var reads = new List<(ulong Time, long Offset, bool IRQ)>();
            var edges = new List<(ulong Time, bool High)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
            uint RecordRead(uint value, long offset)
            {
                if(bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, cpu))
                {
                    reads.Add((machine.ClockSource.CurrentValue.Ticks - start, offset, efm.IRQ.IsSet));
                }
                return value;
            }

            efm.IRQ.AddStateChangedHook(RecordIRQ);
            bus.SetHookAfterPeripheralRead<uint>(efm, RecordRead);
            try
            {
                cpu.IsHalted = false;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(expected[^1].Time + 1_000));
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookAfterPeripheralRead<uint>(efm, null);
                efm.IRQ.RemoveStateChangedHook(RecordIRQ);
            }
            if(edges.Count != 1 || edges[0] != (deadline, true) || reads.Count != expected.Length)
            {
                throw new RecoverableException($"Expected EFM IRQ at {deadline} ns and {expected.Length} reads, got IRQ {string.Join(", ", edges)}, reads {string.Join(", ", reads)}");
            }
            for(var i = 0; i < expected.Length; i++)
            {
                var (time, address, value) = expected[i];
                var sample = (time, (long)(address - Control), time >= deadline);
                if(reads[i] != sample)
                {
                    throw new RecoverableException($"Expected EFM read (ns, offset, IRQ) {sample}, got {reads[i]}");
                }
                Equal(value, (uint)cpu.GetRegister(firstRegister + i).RawValue, $"EFM data in R{firstRegister + i} at {time} ns");
            }
        }

        private static void LoadOTP(YuntuEFM efm, uint address, byte[] data)
        {
            var imagePath = TemporaryFilesManager.Instance.GetTemporaryFile("otp.bin");
            File.WriteAllBytes(imagePath, data);
            efm.LoadNvrReadImage(imagePath, address);
        }

        public static void CheckYuntuEFMMirror(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint address = CalibrationAddress - 8;
            var bus = machine.SystemBus;
            var efm = (YuntuEFM)machine["sysbus.efm"];
            var erased = new byte[16];
            Array.Fill(erased, byte.MaxValue);
            LoadOTP(efm, address, erased);

            bus.WriteDoubleWord(Control + MirrorOffset, bus.ReadDoubleWord(Control) | Done);
            ProgramAndRead(MirrorOffset, address, 0x76543210, 0xfedcba98);
            ProgramAndRead(0, address + 8, 0x12345678, 0x9abcdef0);
            Console.WriteLine("EFM mirror shares OTP data, command timing and completion IRQ");
            Environment.ExitCode = 0;

            void ProgramAndRead(ulong window, uint target, uint low, uint high)
            {
                var other = MirrorOffset - window;
                bus.WriteDoubleWord(NVRAddress + window, target);
                bus.WriteDoubleWord(NVRData0 + window, low);
                bus.WriteDoubleWord(NVRData1 + window, high);
                Equal(target, bus.ReadDoubleWord(NVRAddress + other), "shared OTP address");
                Equal(low, bus.ReadDoubleWord(NVRData0 + other), "shared OTP low word");
                Equal(high, bus.ReadDoubleWord(NVRData1 + other), "shared OTP high word");
                Launch(bus, ProgramNVR, window);
                Equal(ProgramNVR, bus.ReadDoubleWord(Command + other), "shared program command");
                // With the reset prescaler, 90 operation cycles take 45 us.
                var emulation = EmulationManager.Instance.CurrentEmulation;
                emulation.RunFor(TimeInterval.FromNanoseconds(44_999));
                CheckStatus(0, "OTP program one nanosecond before completion");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                CheckStatus(Idle | Done, "OTP program at the deadline");
                bus.WriteDoubleWord(Status + other, Done);
                CheckStatus(Idle, "program completion cleared from the opposite window");

                bus.WriteDoubleWord(NVRData0 + other, 0);
                bus.WriteDoubleWord(NVRData1 + other, 0);
                Launch(bus, ReadNVR, other);
                RunToCompletion();
                CheckStatus(Idle | Done, "OTP read completion");
                Equal(low, bus.ReadDoubleWord(NVRData0 + window), "programmed OTP low word");
                Equal(high, bus.ReadDoubleWord(NVRData1 + window), "programmed OTP high word");
                bus.WriteDoubleWord(Status + window, Done);
                CheckStatus(Idle, "read completion cleared from the original window");
            }

            void CheckStatus(uint expected, string description)
            {
                Equal(expected, bus.ReadDoubleWord(Status), $"{description} at EFM");
                Equal(expected, bus.ReadDoubleWord(Status + MirrorOffset), $"{description} at the mirror");
                Equal(expected & Done, efm.IRQ.IsSet ? 1u : 0u, $"{description} IRQ");
            }
        }

        public static void CheckYuntuEFMNVR(this IMachine machine, string imagePath)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var efm = (YuntuEFM)machine["sysbus.efm"];
            Equal(Idle, bus.ReadDoubleWord(Status), "EFM reset status");
            Equal(0, bus.ReadDoubleWord(NVRAddress), "NVR address reset value");
            Equal(0, bus.ReadDoubleWord(NVRData0), "NVR data 0 reset value");
            Equal(0, bus.ReadDoubleWord(NVRData1), "NVR data 1 reset value");

            LaunchRead(bus, CalibrationAddress);
            CheckAccessError(bus, "read with no NVR image");

            File.WriteAllBytes(imagePath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
            efm.LoadNvrReadImage(imagePath, 0x10000000);
            LaunchRead(bus, 0x10000000);
            CheckAccessError(bus, "READ_NVR cannot expose the AES sector even if a generic image covers it");
            Equal(0, bus.ReadDoubleWord(NVRData0), "denied AES NVR read leaves data 0 unchanged");
            Equal(0, bus.ReadDoubleWord(NVRData1), "denied AES NVR read leaves data 1 unchanged");

            var address = CalibrationAddress - 8;
            efm.LoadNvrReadImage(imagePath, address);
            bus.WriteDoubleWord(Command, ReadNVR);
            CheckAccessError(bus, "read with command register locked");
            LaunchRead(bus, address + 1);
            CheckAccessError(bus, "unaligned address");
            LaunchRead(bus, address - 8);
            CheckAccessError(bus, "address outside loaded phrases");

            var originalPFlash = bus.ReadDoubleWord(0);
            var originalDFlash = bus.ReadDoubleWord(0x00100000);
            bus.WriteDoubleWord(Control, Done);
            LaunchRead(bus, address);
            Equal(0, bus.ReadDoubleWord(Status) & (Idle | Done | AccessError), "read busy status");
            Equal(0, bus.ReadDoubleWord(NVRData0), "data before completion");
            CheckBlockZeroCollision(bus, remapped: false);
            RunToCompletion();
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "first phrase status");
            Equal(0x04030201, bus.ReadDoubleWord(NVRData0), "first phrase data 0");
            Equal(0x08070605, bus.ReadDoubleWord(NVRData1), "first phrase data 1");
            Equal(1, efm.IRQ.IsSet ? 1u : 0u, "completion IRQ");
            Equal(originalPFlash, bus.ReadDoubleWord(0), "PFlash after NVR read");
            Equal(originalDFlash, bus.ReadDoubleWord(0x00100000), "DFlash after NVR read");

            bus.WriteDoubleWord(Status, Done);
            Equal(0, efm.IRQ.IsSet ? 1u : 0u, "completion IRQ after W1C");
            efm.Reset();
            Equal(0, bus.ReadDoubleWord(NVRData0), "data 0 after reset");
            Equal(0, bus.ReadDoubleWord(NVRData1), "data 1 after reset");
            LaunchRead(bus, CalibrationAddress);
            RunToCompletion();
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "second phrase status after reset");
            Equal(0x0c0b0a09, bus.ReadDoubleWord(NVRData0), "second phrase data 0");
            Equal(0x100f0e0d, bus.ReadDoubleWord(NVRData1), "second phrase data 1");

            CheckTemperatureSensor(machine, efm, imagePath);
            Console.WriteLine("IPK EFM NVR read checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckTemperatureSensor(IMachine machine, YuntuEFM efm, string imagePath)
        {
            const uint adcBase = 0x40040000, adcIPC = 0x4007d100, sircEnabled = 0x201;
            const uint adcStatus = adcBase, adcControl = adcBase + 8, config = adcBase + 0x0c;
            const uint timing = adcBase + 0x10, sampling = adcBase + 0x14, channelSelect = adcBase + 0x2c, fifo = adcBase + 0x4c;
            const uint sensorEnable = 1 << 4, adcEnable = 1, adcStart = 4, sequenceComplete = 1 << 3, fifoEmpty = 1 << 6;
            const byte temperatureChannel = 29;
            const uint firstCoefficient = 680, secondCoefficient = 700, firstSample = 0x400, secondSample = 0x420;
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];

            void LoadCoefficient(uint coefficient)
            {
                var phrase = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(phrase, coefficient);
                File.WriteAllBytes(imagePath, phrase);
                efm.LoadNvrReadImage(imagePath, CalibrationAddress);
            }

            void CheckTemperature(uint expectedCoefficient, uint expectedSample, uint expectedCelsius)
            {
                bus.WriteDoubleWord(Status, Done);
                LaunchRead(bus, CalibrationAddress);
                RunToCompletion();
                Equal(Idle | Done, bus.ReadDoubleWord(Status), "temperature coefficient read completes through EFM");
                var coefficient = bus.ReadDoubleWord(NVRData0);
                Equal(expectedCoefficient, coefficient, "READ_NVR returns the selected factory coefficient");

                bus.WriteDoubleWord(adcControl, sensorEnable | adcEnable | adcStart);
                RunToCompletion(2);
                Equal(sequenceComplete, bus.ReadDoubleWord(adcStatus) & (sequenceComplete | fifoEmpty),
                    "ADC0 produces a new temperature conversion");
                var result = bus.ReadDoubleWord(fifo);
                Equal((uint)temperatureChannel << 16 | expectedSample, result, "ADC0 returns the raw temperature code and channel tag");
                bus.WriteDoubleWord(adcStatus, sequenceComplete);

                // The ME05 demo computes temperature in software with a 5 V reference.
                var sensorVolts = (result & 0xfff) * 5f / 4096;
                var celsius = coefficient - (uint)(530 * sensorVolts);
                Equal(expectedCelsius, celsius, "software combines the raw sample and the OTP coefficient");
            }

            bus.WriteDoubleWord(adcIPC, sircEnabled | 2);
            bus.WriteDoubleWord(adcIPC, sircEnabled);
            bus.WriteDoubleWord(adcControl, sensorEnable);
            bus.WriteDoubleWord(config, 0); // One 12-bit conversion per software trigger.
            bus.WriteDoubleWord(timing, 24); // 2 µs startup at 12 MHz.
            bus.WriteDoubleWord(sampling, 4); // Six functional cycles sample the temperature sensor for 500 ns.
            bus.WriteByte(channelSelect, temperatureChannel);
            bus.WriteDoubleWord(adcControl, sensorEnable | adcEnable);
            RunToCompletion(2);

            adc.SetSample(temperatureChannel, firstSample);
            LoadCoefficient(firstCoefficient);
            CheckTemperature(firstCoefficient, firstSample, 18);
            LoadCoefficient(secondCoefficient);
            CheckTemperature(secondCoefficient, firstSample, 38);
            adc.SetSample(temperatureChannel, secondSample);
            CheckTemperature(secondCoefficient, secondSample, 17);
        }

        public static void CheckYuntuEFMOTP(this IMachine machine, string imagePath)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var efm = (YuntuEFM)machine["sysbus.efm"];
            const uint first = 0x76543210, second = 0xfedcba98, fail = 1 << 6;
            var erased = new byte[16];
            Array.Fill(erased, byte.MaxValue);
            var address = CalibrationAddress - 8;

            bus.WriteDoubleWord(NVRAddress, address);
            Launch(bus, ProgramNVR);
            CheckAccessError(bus, "program without a loaded OTP phrase");
            File.WriteAllBytes(imagePath, erased);
            efm.LoadNvrReadImage(imagePath, address);
            bus.WriteDoubleWord(Control, bus.ReadDoubleWord(Control) | Done);
            bus.WriteDoubleWord(NVRAddress, address);
            bus.WriteDoubleWord(NVRData0, first);
            bus.WriteDoubleWord(NVRData1, second);
            Launch(bus, ProgramNVR);
            RunToCompletion(44);
            Equal(0, bus.ReadDoubleWord(Status), "OTP program remains busy at 44 us");
            CheckBlockZeroCollision(bus, remapped: false);
            bus.WriteDoubleWord(NVRAddress, address + 8);
            bus.WriteDoubleWord(NVRData0, 0);
            bus.WriteDoubleWord(NVRData1, 0);
            RunToCompletion();
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "OTP program completes at 45 us");
            Equal(1, efm.IRQ.IsSet ? 1u : 0u, "OTP program signals completion IRQ");

            LaunchRead(bus, address);
            RunToCompletion();
            Equal(first, bus.ReadDoubleWord(NVRData0), "programmed OTP captures DATA0 at command launch");
            Equal(second, bus.ReadDoubleWord(NVRData1), "programmed OTP captures DATA1 at command launch");

            bus.WriteDoubleWord(NVRData0, 0);
            bus.WriteDoubleWord(NVRData1, 0);
            Launch(bus, ProgramNVR);
            RunToCompletion(45);
            Equal(Idle | Done | fail, bus.ReadDoubleWord(Status), "OTP rejects programming a second time");
            bus.WriteDoubleWord(Status, Done | fail);
            Launch(bus, EraseNVR);
            CheckAccessError(bus, "OTP does not accept an erase command");

            machine.Reset();
            cpu.IsHalted = true;
            LaunchRead(bus, address);
            RunToCompletion();
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "first OTP read after reset completes");
            Equal(first, bus.ReadDoubleWord(NVRData0), "OTP programming survives MCU reset");
            Equal(second, bus.ReadDoubleWord(NVRData1), "failed operations preserve the second programmed word");
            LaunchRead(bus, address + 8);
            RunToCompletion();
            Equal(Idle | Done, bus.ReadDoubleWord(Status), "adjacent OTP read after reset completes");
            Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData0), "the adjacent OTP phrase is untouched");
            Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData1), "both words of the adjacent OTP phrase are untouched");

            Launch(bus, BootSwap);
            RunToCompletion(45);
            machine.Reset();
            cpu.IsHalted = true;
            Equal(Idle | BootInfo, bus.ReadDoubleWord(Status), "boot swap remaps the PFlash banks");
            LaunchRead(bus, address);
            CheckBlockZeroCollision(bus, remapped: true);
            RunToCompletion();
            Equal(Idle | Done | BootInfo, bus.ReadDoubleWord(Status), "OTP read completes after remap");
            Equal(first, bus.ReadDoubleWord(NVRData0), "OTP read retains the physical phrase after remap");
            Equal(uint.MaxValue, bus.ReadDoubleWord(UpperBank), "remapped block is readable after OTP read");

            Launch(bus, LoadAESKey);
            CheckBlockZeroCollision(bus, remapped: true);
            machine.Reset();
            cpu.IsHalted = true;
            RunToCompletion();
            Equal(Idle | BootInfo, bus.ReadDoubleWord(Status), "reset cancels AES transfer before completion");
            Equal(uint.MaxValue, bus.ReadDoubleWord(UpperBank), "reset releases the remapped AES NVR block");

            bus.WriteDoubleWord(NVRAddress, address + 8);
            bus.WriteDoubleWord(NVRData0, first);
            bus.WriteDoubleWord(NVRData1, second);
            Launch(bus, ProgramNVR);
            CheckBlockZeroCollision(bus, remapped: true);
            machine.Reset();
            cpu.IsHalted = true;
            RunToCompletion(45);
            LaunchRead(bus, address + 8);
            RunToCompletion();
            Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData0), "reset before completion leaves the OTP phrase erased");
            Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData1), "reset cancels both staged OTP data words");

            if(!File.ReadAllBytes(imagePath).AsSpan().SequenceEqual(erased))
            {
                throw new RecoverableException("OTP programming modified the source image");
            }

            Console.WriteLine("IPK EFM OTP programming checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckBlockZeroCollision(IBusController bus, bool remapped)
            => CheckBankCollision(bus, remapped, remapped ? BootInfo : 0);

        private static void CheckBankCollision(IBusController bus, bool busyUpperBank, uint statusFlags)
        {
            Equal(uint.MaxValue, bus.ReadDoubleWord(busyUpperBank ? 0 : UpperBank),
                "the other PFlash bank is readable during the NVR command");
            Equal(uint.MaxValue, bus.ReadDoubleWord(0x00100000), "DFlash is readable during the NVR command");
            try
            {
                bus.ReadDoubleWord(busyUpperBank ? UpperBank : 0);
                throw new RecoverableException("The NVR command left its PFlash bank accessible");
            }
            catch(BusAccessException)
            {
                Equal(AccessError | statusFlags, bus.ReadDoubleWord(Status),
                    "read in the occupied NVR block signals ACCERR");
                bus.WriteDoubleWord(Status, AccessError);
            }
        }

        private static void LaunchRead(IBusController bus, uint address)
        {
            bus.WriteDoubleWord(NVRAddress, address);
            Launch(bus, ReadNVR);
        }

        public static void CheckYuntuEFMOTPAccess(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, code = 0x20000100, handler = 0x20000200;
            const uint address = CalibrationAddress;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            bus.WriteDoubleWord(vectors + 3 * 4, handler | 1);
            cpu.VectorTableOffset = vectors;
            cpu.AssembleBlock(code, $"ldr r0, =0x{address:x}\nldr r1, [r0]\nb .");
            cpu.AssembleBlock(handler, "b .");
            cpu.IsHalted = false;
            RunToCompletion(100);
            cpu.IsHalted = true;
            Equal(3, bus.ReadDoubleWord(0xe000ed04) & 0x1ff, "direct OTP load escalates to HardFault with BusFault disabled");
            Equal(0x8200, bus.ReadDoubleWord(0xe000ed28) & 0xff00, "direct OTP load raises a precise bus fault");
            Equal(address, bus.ReadDoubleWord(0xe000ed38), "fault address identifies the OTP word");
            Console.WriteLine("IPK EFM direct OTP access raises HardFault");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEFMNVRPersistence(this IMachine machine, bool customer, bool reopening, string directory)
        {
            Environment.ExitCode = 1;
            var address = customer ? CustomerSector : CalibrationAddress - 8;
            var source = Path.Combine(directory, customer ? "customer.bin" : "otp.bin");
            var profileDirectory = Path.Combine(directory, customer ? "customer" : "otp");
            var profile = Path.Combine(profileDirectory, $"mcu-nvr-{address:x8}.bin");
            var erased = new byte[customer ? 0x400 : 16];
            Array.Fill(erased, byte.MaxValue);
            var programmed = (byte[])erased.Clone();
            Convert.FromHexString(customer ? "feffffff5a5a5a5a" : "54761032dcfe98ba").CopyTo(programmed, customer ? 8 : 0);
            if(reopening)
            {
                CheckFile(profile, programmed);
            }
            else
            {
                File.WriteAllBytes(source, erased);
                Directory.CreateDirectory(profileDirectory);
                File.Copy(source, profile);
            }

            var efm = (YuntuEFM)machine["sysbus.efm"];
            if(!customer && !reopening)
            {
                const uint fail = 1 << 6;
                var bus = machine.SystemBus;
                var damaged = Path.Combine(profileDirectory, "truncated.bin");
                File.Copy(source, damaged);
                efm.LoadNvrState(damaged, address);
                bus.WriteDoubleWord(NVRAddress, address + 8);
                bus.WriteDoubleWord(NVRData0, 0x32107654);
                bus.WriteDoubleWord(NVRData1, 0xba98fedc);
                Launch(bus, ProgramNVR);
                RunToCompletion(44);
                Equal(0, bus.ReadDoubleWord(Status), "OTP is busy before the backing file shrinks");
                var truncated = erased[..8];
                File.WriteAllBytes(damaged, truncated);
                RunToCompletion();
                Equal(Idle | Done | fail, bus.ReadDoubleWord(Status), "OTP rejects a truncated backing file");
                CheckFile(damaged, truncated);
                bus.WriteDoubleWord(Status, Done | fail);
                LaunchRead(bus, address + 8);
                RunToCompletion();
                Equal(Idle | Done, bus.ReadDoubleWord(Status), "OTP read after a failed program completes");
                Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData0), "the failed program leaves the low word erased");
                Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData1), "the failed program leaves the high word erased");
            }
            efm.LoadNvrState(profile, address);
            if(customer)
            {
                CheckCustomerNVR(machine, erase: reopening);
                CheckFile(profile, reopening ? erased : programmed);
            }
            else
            {
                var replacement = Path.Combine(profileDirectory, "replacement.bin");
                if(!reopening)
                {
                    File.Copy(source, replacement);
                }
                CheckOTPProfile(machine, address, reopening, () =>
                {
                    try
                    {
                        efm.LoadNvrState(replacement, address);
                        throw new RecoverableException("EFM replaced the NVR image during OTP programming");
                    }
                    catch(InvalidOperationException)
                    {
                        Equal(0, machine.SystemBus.ReadDoubleWord(Status), "the rejected reload leaves OTP programming busy");
                        CheckFile(profile, programmed);
                    }
                });
                if(reopening)
                {
                    Convert.FromHexString("dcfe98ba54761032").CopyTo(programmed, 8);
                }
                CheckFile(profile, programmed);
                CheckFile(replacement, erased);
            }
            CheckFile(source, erased);
            Console.WriteLine($"IPK EFM NVR persistence checks passed for 0x{address:x8}");
            Environment.ExitCode = 0;

            void CheckFile(string path, byte[] expected)
            {
                if(!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                {
                    throw new RecoverableException($"Unexpected NVR contents in {path}");
                }
            }
        }

        public static void CheckYuntuEFMOTPProfile(this IMachine machine, uint address, bool reopening)
        {
            Environment.ExitCode = 1;
            CheckOTPProfile(machine, address, reopening);
            Console.WriteLine("IPK EFM OTP profile checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckOTPProfile(IMachine machine, uint address, bool reopening, Action checkBusy = null)
        {
            var bus = machine.SystemBus;
            const uint first = 0x32107654, second = 0xba98fedc, fail = 1 << 6;
            if(reopening)
            {
                LaunchRead(bus, address);
                RunToCompletion();
                Equal(Idle | Done, bus.ReadDoubleWord(Status), "reopened OTP profile read completes");
                Equal(first, bus.ReadDoubleWord(NVRData0), "reopened OTP profile retains the first word");
                Equal(second, bus.ReadDoubleWord(NVRData1), "reopened OTP profile retains the second word");

                StartOTPProgram(address, 0, 0);
                RunToCompletion(45);
                Equal(Idle | Done | fail, bus.ReadDoubleWord(Status), "reopened profile still rejects reprogramming");
                LaunchRead(bus, address + 8);
                RunToCompletion();
                Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData0), "interrupted command leaves the second phrase erased");
                Equal(uint.MaxValue, bus.ReadDoubleWord(NVRData1), "interrupted command leaves both words erased");
            }
            else
            {
                StartOTPProgram(address, first, second);
                RunToCompletion(45);
                Equal(Idle | Done, bus.ReadDoubleWord(Status), "first OTP program completes");
            }

            StartOTPProgram(address + 8, second, first);
            RunToCompletion(20);
            checkBusy?.Invoke();
            if(reopening)
            {
                RunToCompletion(25);
            }
            Equal(reopening ? Idle | Done : 0, bus.ReadDoubleWord(Status), "second OTP program state at shutdown");

            void StartOTPProgram(uint target, uint low, uint high)
            {
                bus.WriteDoubleWord(NVRAddress, target);
                bus.WriteDoubleWord(NVRData0, low);
                bus.WriteDoubleWord(NVRData1, high);
                Launch(bus, ProgramNVR);
            }
        }

        public static void CheckYuntuEFMCustomerNVR(this IMachine machine, bool erase)
        {
            Environment.ExitCode = 1;
            CheckCustomerNVR(machine, erase);
            Console.WriteLine("IPK EFM customer NVR profile checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckCustomerNVR(IMachine machine, bool erase)
        {
            var bus = machine.SystemBus;
            const ulong customerKey = 0x40010204, protection = 0x40010024;
            const uint phrase = CustomerSector + 8, key = 0x4dff32;
            const uint mask = ~1u, tag = 0x5a5a5a5a, keyMatch = 1u << 13;

            LaunchRead(bus, phrase);
            CheckAccessError(bus, "CUS_NVR read without a matching key");
            if(erase)
            {
                Equal(mask, bus.ReadDoubleWord(protection), "the reopened profile initializes PFlash0 protection");
                ReadPhrase(mask, tag);
                bus.WriteDoubleWord(customerKey, key);
                bus.WriteDoubleWord(Status, Done);
                bus.WriteDoubleWord(NVRAddress, CustomerSector);
                Launch(bus, EraseNVR);
                Equal(keyMatch, bus.ReadDoubleWord(Status), "CUS_NVR erase is busy");
                RunToCompletion(16_000);
                Equal(Idle | Done | keyMatch, bus.ReadDoubleWord(Status), "CUS_NVR erase completes");
                Equal(mask, bus.ReadDoubleWord(protection), "erase preserves the live protection until reset");
            }
            else
            {
                bus.WriteDoubleWord(customerKey, key ^ 1);
                bus.WriteDoubleWord(NVRAddress, phrase);
                bus.WriteDoubleWord(NVRData0, mask);
                bus.WriteDoubleWord(NVRData1, tag);
                Launch(bus, ProgramNVR);
                CheckAccessError(bus, "CUS_NVR program with the wrong key");

                bus.WriteDoubleWord(customerKey, key);
                Launch(bus, ProgramNVR);
                Equal(keyMatch, bus.ReadDoubleWord(Status), "CUS_NVR program is busy");
                CheckBankCollision(bus, busyUpperBank: true, statusFlags: keyMatch);
                RunToCompletion(45);
                Equal(Idle | Done | keyMatch, bus.ReadDoubleWord(Status), "CUS_NVR program completes");
                Equal(uint.MaxValue, bus.ReadDoubleWord(protection), "program leaves live protection at the reset mask");
            }

            machine.Reset();
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            Equal(Idle, bus.ReadDoubleWord(Status), "reset clears key match");
            Equal(erase ? uint.MaxValue : mask, bus.ReadDoubleWord(protection), "reset loads the current CUS_NVR protection");
            ReadPhrase(erase ? uint.MaxValue : mask, erase ? uint.MaxValue : tag);

            void ReadPhrase(uint low, uint high)
            {
                bus.WriteDoubleWord(customerKey, key);
                LaunchRead(bus, phrase);
                RunToCompletion();
                Equal(Idle | Done | keyMatch, bus.ReadDoubleWord(Status), "authorized CUS_NVR read completes");
                Equal(low, bus.ReadDoubleWord(NVRData0), "CUS_NVR low word");
                Equal(high, bus.ReadDoubleWord(NVRData1), "CUS_NVR high word");
            }
        }

        private static void Launch(IBusController bus, uint command, ulong window = 0)
        {
            bus.WriteDoubleWord(CommandUnlock + window, UnlockValue);
            bus.WriteDoubleWord(Command + window, command);
        }

        private static void CheckAccessError(IBusController bus, string description)
        {
            Equal(Idle | AccessError, bus.ReadDoubleWord(Status), description);
            bus.WriteDoubleWord(Status, AccessError);
        }

        private static void RunToCompletion(ulong microseconds = 1)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const ulong Control = 0x40010000, Status = 0x40010004, Command = 0x40010008;
        private const ulong MirrorOffset = 0x800;
        private const ulong NVRAddress = 0x40010018, NVRData0 = 0x4001001c, NVRData1 = 0x40010020, CommandUnlock = 0x40010200;
        private const uint UnlockValue = 0xfd9573f5;
        private const uint LoadAESKey = 0x20, BootSwap = 0x30, ProgramNVR = 0x40, EraseNVR = 0x41, ReadNVR = 0x42;
        private const uint Idle = 1 << 7, AccessError = 1 << 3, Done = 1, BootInfo = 1 << 15;
        private const uint UpperBank = 0x80000, CalibrationAddress = 0x100103f8, CustomerSector = 0x10030000;
    }
}
