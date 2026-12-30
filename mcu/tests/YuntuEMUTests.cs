using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuEMUTests
    {
        public static void CheckYuntuEMU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new Fixture(machine);
            fixture.CheckCPUCorrectionTiming();
            machine.Reset();
            fixture.CheckGuestDMAErrorTiming();
            machine.Reset();
            fixture.CheckGuestGateFault();
            machine.Reset();
            fixture.CheckConfiguration();
            fixture.CheckCorrectableReadErrors();
            fixture.CheckCounter();
            fixture.CheckIPCReset();
            fixture.CheckDMAReadErrors();
            fixture.CheckDMAFaultDuringReload();
            fixture.CheckCPUReadErrors();
            fixture.CheckSystemResetFlags();
            CheckArmedSnapshot(machine, fixture);
            Console.WriteLine("IPK EMU checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEMUZeroSyndrome(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new Fixture(machine).CheckZeroSyndrome();
            Console.WriteLine("IPK EMU zero-syndrome checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEMUInterruptMonitor(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new Fixture(machine).CheckInterruptMonitor();
            Console.WriteLine("INTM measures IRQ44 from a corrected SRAM load");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEMUGuestFlagTransfer(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new Fixture(machine).CheckGuestFlagTransfer();
            Console.WriteLine("Guest EMU LDMIA and STMIA transfer ERIE and ERIF once each");
            Environment.ExitCode = 0;
        }

        private static void CheckArmedSnapshot(IMachine machine, Fixture fixture)
        {
            var manager = EmulationManager.Instance;
            if(!manager.CurrentEmulation.TryGetMachineName(machine, out var name))
            {
                throw new RecoverableException("EMU test machine has no name");
            }
            var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-emu-{Guid.NewGuid():N}.save");
            try
            {
                fixture.ArmForSnapshot();
                manager.Save(snapshot);
                manager.Load(snapshot);
                if(!manager.CurrentEmulation.TryGetMachineByName(name, out var restored))
                {
                    throw new RecoverableException("EMU test machine is absent from the snapshot");
                }
                new Fixture(restored).CheckAfterRestore();
            }
            finally
            {
                File.Delete(snapshot);
            }
        }

        private sealed class Fixture
        {
            public Fixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                nvic = (YuntuNVIC)machine["sysbus.nvic"];
                cpu = (YuntuCortexM)machine["sysbus.cpu"];
                dma = (YuntuDMA)machine["sysbus.dma"];
            }

            public void CheckZeroSyndrome()
            {
                // In the modeled Hamming code, positions 5, 6, 9 and 10 XOR to zero with even parity.
                // The ME05 check matrix is unknown.
                const uint mask = 0x36, injected = LowerData ^ mask;
                Write(ClockControl, 1);
                Write(DMAClockGate, 1);
                Write(LowerWord, LowerData);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, mask);
                Write(InterruptEnable, LowerBank | (LowerBank << 16));
                Write(ChannelEnable, LowerBank);
                Write(GlobalEnable, 1);
                Equal(injected, Read(LowerWord), "an undetected error changes the data on the bus");

                StartDMA(LowerWord, DMAScratch, 4);
                Equal(DMAChannelBit, Read(DMADone), "DMA completes the zero-syndrome read");
                Equal(injected, Read(DMAScratch), "DMA copies the undetected error");

                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={LowerWord}
ldr r1, [r0]
ldrb r2, [r0]
wfi
b .");
                RunAndCheckErrorIRQ(cpu, 3);
                Equal(injected, (uint)cpu.GetRegister(1).RawValue, "LDR sees the undetected error");
                Equal(injected & 0xff, (uint)cpu.GetRegister(2).RawValue, "LDRB sees the altered low byte");
                Equal(0, Read(InterruptFlags), "zero syndrome leaves SCIF and NCIF clear");
                Equal(0, Read(NvicPending) & ErrorIRQ, "IRQ44 stays clear across all three access paths");
                Equal(0, Read(LowerErrorCounter), "zero syndrome counts no corrections");
                Equal(0, Read(LowerErrorAddress), "zero syndrome captures no fault address");

                // A silent read must leave the preceding error report available to firmware.
                const uint previousWord = LowerWord - 4;
                Write(previousWord, NeighborData);
                Write(LowerInjectAddress, previousWord);
                Write(LowerDataBits, 1);
                Write(ChannelEnable, LowerBank);
                Equal(NeighborData, Read(previousWord), "a single data-bit error is corrected");
                var syndrome = Read(LowerErrorSyndrome);
                Expect(syndrome != 0, "the previous correction recorded a syndrome");
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, mask);
                Write(ChannelEnable, LowerBank);
                Equal(injected, Read(LowerWord), "an outstanding report does not suppress injection");
                Equal(previousWord, Read(LowerErrorAddress), "silent reads preserve the previous error address");
                Equal(syndrome, Read(LowerErrorSyndrome), "silent reads preserve the previous syndrome");
                Equal(1, Read(LowerErrorCounter), "only the preceding correction is counted");
                Equal(LowerBank, Read(InterruptFlags), "the previous SCIF0 stays set");
                Write(ChannelEnable, 0);
                Equal(LowerData, Read(LowerWord), "disarming reveals the original SRAM word");
            }

            public void CheckGuestFlagTransfer()
            {
                var emu = (YuntuEMU)machine["sysbus.emu"];
                Write(ClockControl, 1);
                Write(LowerWord, LowerData);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(InterruptEnable, BothBanks);
                Write(ChannelEnable, LowerBank);
                Write(GlobalEnable, 1);
                Equal(LowerData, Read(LowerWord), "a corrected SRAM_L read sets SCIF0");
                Expect(emu.IRQ.IsSet, "IRQ44 is high before the guest acknowledges SCIF0");

                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
movw r0, #{InterruptEnable & 0xffff}
movt r0, #{InterruptEnable >> 16}
mov r3, r0
ldmia.w r0!, {{r1-r2}}
stmia.w r3!, {{r1-r2}}
wfi
b .");
                var transfers = new List<(Access Operation, long Offset, uint Value)>();
                uint Record(Access operation, uint value, long offset)
                {
                    transfers.Add((operation, offset, value));
                    return value;
                }
                bus.SetHookAfterPeripheralRead<uint>(emu, (value, offset) => Record(Access.Read, value, offset));
                bus.SetHookBeforePeripheralWrite<uint>(emu, (value, offset) => Record(Access.Write, value, offset));
                try
                {
                    RunAndCheckErrorIRQ(cpu, 3, (400, false));
                }
                finally
                {
                    bus.SetHookAfterPeripheralRead<uint>(emu, null);
                    bus.SetHookBeforePeripheralWrite<uint>(emu, null);
                }

                const long erie = InterruptEnable - BaseAddress, erif = InterruptFlags - BaseAddress;
                var expected = new[] {
                    (Access.Read, erie, BothBanks), (Access.Read, erif, LowerBank),
                    (Access.Write, erie, BothBanks), (Access.Write, erif, LowerBank),
                };
                Expect(transfers.SequenceEqual(expected), $"unexpected ERIE/ERIF transfers: {string.Join(", ", transfers)}");
                Equal(BothBanks, (uint)cpu.GetRegister(1).RawValue, "LDMIA reads both enabled channels");
                Equal(LowerBank, (uint)cpu.GetRegister(2).RawValue, "LDMIA reads only SCIF0");
                Equal(BothBanks, Read(InterruptEnable), "STMIA preserves ERIE");
                Equal(0, Read(InterruptFlags), "STMIA acknowledges SCIF0 by writing it back");
                Expect(!emu.IRQ.IsSet, "W1C lowers IRQ44");
            }

            public void CheckGuestDMAErrorTiming()
            {
                const uint cfsr = 0xe000ed28, hfsr = 0xe000ed2c, untouched = 0xdeadbeef;
                Write(ClockControl, 1);
                Write(DMAClockGate, 1);
                Write(LowerWord, LowerData);
                Write(UpperWord, UpperData);
                Write(DMAScratch, untouched);
                Write(DMAScratch + 4, untouched);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(UpperInjectAddress, UpperWord);
                Write(UpperDataBits, 3);
                Write(InterruptEnable, NonCorrectableUpper);
                Write(ChannelEnable, BothBanks);
                Write(GlobalEnable, 1);
                Write(DMAErrorEnable, DMAChannelBit);
                ConfigureDMA(LowerWord, DMAScratch, 8);
                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
movw r0, #{DMABase & 0xffff}
movt r0, #{DMABase >> 16}
movs r1, #{DMAChannelBit}
str.n r1, [r0, #{DMAStart - DMABase}]
ldr.n r2, [r0, #{DMAErrorStatus - DMABase}]
wfi
b .");
                // Both reads execute inside the guest START store after three instructions.
                RunAndCheckErrorIRQ(dma, 3, (300, true));
                Equal(DMAErrorValid | DMASourceBusError | DMAChannel, (uint)cpu.GetRegister(2).RawValue,
                    "the instruction after START reads the DMA source error");
                Equal(0, Read(cfsr) | Read(hfsr), "the DMA fault leaves the CPU fault registers clear");
                Equal(LowerBank | NonCorrectableUpper, Read(InterruptFlags), "EMU reports both DMA source reads");
                Equal(1, Read(LowerErrorCounter), "DMA corrects the first word exactly once");
                Equal(0, Read(UpperErrorCounter), "the failing read is uncorrectable");
                Equal(LowerData, Read(DMAScratch), "DMA copies the corrected word before the fault");
                Equal(untouched, Read(DMAScratch + 4), "DMA leaves the faulting destination untouched");
                Equal(UpperWord, Read(DMADescriptor), "DMA stops at the uncorrectable source address");
                Equal(DMAScratch + 4, Read(DMADescriptor + 0x10), "DMA advances the destination only once");
                Equal(0, Read(DMADone) | Read(DMAComplete), "the fault prevents DMA completion");
            }

            public void CheckGuestGateFault()
            {
                const uint unread = 0xa5, faultStatus = 0xe000ed28;
                Write(ClockControl, 1);
                Write(LowerWord, LowerData);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(ChannelEnable, LowerBank);
                Write(GlobalEnable, 1);
                Equal(LowerData, Read(LowerWord), "a masked correction sets SCIF0");
                Write(GlobalEnable, 0);

                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                Write(VectorTable + 3 * 4, BusFaultHandler | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
movw r0, #{InterruptEnable & 0xffff}
movt r0, #{InterruptEnable >> 16}
movs r1, #{LowerBank}
movs r2, #0
str.n r1, [r0]
nop
str.n r2, [r0]
ldr r3, ={ClockControl}
ldr r4, ={ResultAddress}
str r2, [r3]
movs r5, #{unread}
ldr.n r5, [r0, #{LowerErrorCounter - InterruptEnable}]
str.n r1, [r0, #{InterruptFlags - InterruptEnable}]
str r1, [r3]
ldr r6, [r0, #{InterruptFlags - InterruptEnable}]
str r1, [r0, #{InterruptFlags - InterruptEnable}]
ldr r7, [r0, #{LowerErrorCounter - InterruptEnable}]
wfi
b .");
                // Log each failure, clear CFSR and skip only the rejected 16-bit instruction.
                cpu.AssembleBlock(BusFaultHandler, $@"
ldr r0, ={faultStatus}
mrs r1, ipsr
ldr r2, [r0]
ldr r3, [r0, #16]
stmia r4!, {{r1, r2, r3}}
str r2, [r0]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
                RunAndCheckErrorIRQ(cpu, 8, (400, true), (600, false));
                Equal(ResultAddress + 24, (uint)cpu.GetRegister(4).RawValue, "two EMU accesses fault with IPC114 closed");
                CheckFault(ResultAddress, LowerErrorCounter);
                CheckFault(ResultAddress + 12, InterruptFlags);
                Equal(unread, (uint)cpu.GetRegister(5).RawValue, "the rejected load preserves its destination");
                Equal(LowerBank, (uint)cpu.GetRegister(6).RawValue, "the rejected W1C leaves SCIF0 set");
                Equal(1, (uint)cpu.GetRegister(7).RawValue, "the counter survives the clock gate");
                Equal(0, Read(InterruptFlags), "W1C succeeds with the clock restored");

                void CheckFault(uint record, uint address)
                {
                    Equal(3, Read(record), "guest access to the gated EMU escalates to HardFault");
                    Equal(0x8200, Read(record + 4) & 0xff00, "the precise bus fault records an address");
                    Equal(address, Read(record + 8), "BFAR identifies the gated EMU register");
                }
            }

            public void CheckConfiguration()
            {
                Write(ClockControl, 1);
                Equal(0, Read(GlobalEnable), "GEN reset value");
                Equal(0, Read(ChannelEnable), "channel enables reset value");
                Equal(0, Read(InterruptEnable), "interrupt enables reset value");
                Equal(0, Read(InterruptFlags), "interrupt flags reset value");
                Equal(0, Read(LowerErrorCounter), "SRAM_L count reset value");
                Equal(0, Read(UpperErrorCounter), "SRAM_U count reset value");
                Write(GlobalEnable, uint.MaxValue);
                Equal(1, Read(GlobalEnable), "GEN masks reserved bits");
                Write(ChannelEnable, uint.MaxValue);
                Equal(3, Read(ChannelEnable), "channel enables mask reserved bits");
                Write(UpperCheckBits, uint.MaxValue);
                Equal(0x7f, Read(UpperCheckBits), "check-bit mask is seven bits wide");
                Equal(1, Read(ChannelEnable), "writing SRAM_U check bits disarms only channel 1");
                Write(ChannelEnable, 3);
                Write(LowerDataBits, 1);
                Equal(2, Read(ChannelEnable), "writing SRAM_L data bits disarms only channel 0");
                Write(ChannelEnable, 3);
                Write(LowerInjectAddress, LowerWord);
                Equal(2, Read(ChannelEnable), "writing SRAM_L address disarms only channel 0");
                Write(ChannelEnable, 0);
                Write(InterruptEnable, uint.MaxValue);
                Equal(0x00030003, Read(InterruptEnable), "ERIE masks reserved bits");
                Write(InterruptEnable, 0);
            }

            public void CheckCorrectableReadErrors()
            {
                Write(GlobalEnable, 0);
                Write(LowerWord, LowerData);
                Write(UpperWord, UpperData);
                Write(UpperNeighbor, NeighborData);
                Write(UpperInjectAddress, UpperWord);
                Write(UpperCheckBits, 1);
                Write(ChannelEnable, BothBanks);
                Equal(LowerData, Read(LowerWord), "GEN off bypasses the armed channel");
                Equal(0, Read(InterruptFlags), "GEN off leaves flags clear");
                Write(GlobalEnable, 1);
                Write(ChannelEnable, 0);
                Equal(LowerData, Read(LowerWord), "a disarmed channel bypasses injection");
                Equal(0, Read(InterruptFlags), "channel disabled leaves flags clear");

                Write(ChannelEnable, BothBanks);
                Write(LowerWord, LowerData);
                Equal(NeighborData, Read(UpperNeighbor), "nonmatching SRAM_U address bypasses injection");
                Equal(0, Read(InterruptFlags), "memory writes and address misses leave flags clear");
                Equal(LowerData, Read(LowerWord), "correcting a data-bit fault returns the stored word");
                Equal(LowerBank, Read(InterruptFlags), "SRAM_L sets only SCIF0");
                Equal(LowerWord, Read(LowerErrorAddress), "SRAM_L captures the fault address");
                Equal(1, Read(LowerErrorCounter), "SRAM_L counts the corrected read");
                Equal(0, Read(UpperErrorCounter), "SRAM_U count is independent");
                Equal(0, Read(NvicPending) & ErrorIRQ, "ERIE zero masks the error interrupt");

                Write(InterruptEnable, UpperBank);
                Equal(0, Read(NvicPending) & ErrorIRQ, "SRAM_U mask cannot route an SRAM_L error");
                Equal(UpperData, Read(UpperWord), "correcting a check-bit fault returns the stored word");
                Equal(BothBanks, Read(InterruptFlags), "SRAM_U adds SCIF1");
                Equal(UpperWord, Read(UpperErrorAddress), "SRAM_U captures its own fault address");
                Equal(1, Read(UpperErrorCounter), "SRAM_U counts its own corrected read");
                Equal(ErrorIRQ, Read(NvicPending) & ErrorIRQ, "EMU sets NVIC pending for IRQ44");
                Expect(!nvic.IRQ.IsSet, "IRQ44 remains masked at the CPU");
                Write(InterruptEnable, 0);

                Write(ChannelEnable, 0);
                Equal(LowerData, Read(LowerWord), "disarming reveals the unchanged SRAM_L data");
                Equal(UpperData, Read(UpperWord), "disarming reveals the unchanged SRAM_U data");
                Equal(BothBanks, Read(InterruptFlags), "disarming preserves the error flags");
            }

            public void CheckCounter()
            {
                Write(UpperInjectAddress, 0);
                Write(ChannelEnable, UpperBank);
                Equal(NeighborData, Read(UpperNeighbor), "a zero match address covers other SRAM_U words");
                Equal(UpperNeighbor, Read(UpperErrorAddress), "wildcard match captures the actual address");
                Equal(2, Read(UpperErrorCounter), "wildcard match increments the count");
                Equal(LowerData, Read(LowerWord), "SRAM_U wildcard does not inject into SRAM_L");
                Equal(1, Read(LowerErrorCounter), "SRAM_L count is unaffected by SRAM_U wildcard");
                for(var read = 0; read < 260; read++)
                {
                    Equal(UpperData, Read(UpperWord), "corrected SRAM_U data");
                }
                Equal(0xff, Read(UpperErrorCounter), "correctable counter saturates at FF");
                Write(UpperErrorCounter, 4);
                Equal(0xff, Read(UpperErrorCounter), "writing a nonzero value preserves the count");
                bus.WriteByte(UpperErrorCounter, 0);
                Equal(0xff, Read(UpperErrorCounter), "writing a partial zero preserves the count");
                Write(UpperErrorCounter, 0);
                Equal(0, Read(UpperErrorCounter), "writing a whole zero clears the count");
                Equal(1, Read(LowerErrorCounter), "clearing SRAM_U count preserves SRAM_L count");
                Equal(BothBanks, Read(InterruptFlags), "clearing a counter preserves error flags");
            }

            public void CheckIPCReset()
            {
                Write(InterruptEnable, BothBanks);
                Write(ClockControl, 3);
                Write(InterruptFlags, BothBanks);
                Write(InterruptEnable, BothBanks);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 3);
                Write(ChannelEnable, LowerBank);
                Write(GlobalEnable, 1);
                Equal(BothBanks, Read(InterruptFlags), "ERIF writes are ignored while SWREN is asserted");
                Write(ClockControl, 1);
                Equal(0, Read(GlobalEnable), "IPC SWREN clears GEN");
                Equal(0, Read(ChannelEnable), "IPC SWREN clears channel enables");
                Equal(0, Read(InterruptEnable), "IPC SWREN clears ERIE");
                Equal(0, Read(UpperCheckBits), "IPC SWREN clears the programmed check-bit mask");
                Equal(0, Read(LowerInjectAddress), "IPC SWREN clears the programmed injection address");
                Equal(0, Read(LowerDataBits), "IPC SWREN clears the programmed data mask");
                Equal(LowerData, Read(LowerWord), "EMU reset preserves SRAM_L data");
                Equal(UpperData, Read(UpperWord), "EMU reset preserves SRAM_U data");
                Equal(BothBanks, Read(InterruptFlags), "IPC SWREN preserves error flags");
                Write(InterruptFlags, LowerBank);
                Equal(UpperBank, Read(InterruptFlags), "writing one clears only the selected flag");
                Write(InterruptFlags, UpperBank);
                Equal(0, Read(InterruptFlags), "both correctable flags can be cleared");
            }

            public void CheckDMAReadErrors()
            {
                Write(DMAClockGate, 1);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(UpperInjectAddress, UpperWord);
                Write(UpperDataBits, 3);
                Write(InterruptEnable, NonCorrectableUpper);
                Write(ChannelEnable, BothBanks);
                Write(GlobalEnable, 1);
                Write(DMAErrorEnable, DMAChannelBit);

                Write(DMAScratch, UpperData);
                StartDMA(DMAScratch, UpperWord, 4);
                Equal(DMAChannelBit, Read(DMADone), "a DMA write to the target completes");
                Equal(0, Read(InterruptFlags), "the EMU injection applies to reads");
                Write(DMADone, DMAChannelBit);
                Write(DMAComplete, DMAChannelBit);

                Write(DMAScratch, 0xfeedface);
                Write(DMAScratch + 4, 0xdeadbeef);
                StartDMA(LowerWord, DMAScratch, 8);
                Equal(LowerData, Read(DMAScratch), "the first DMA beat sees corrected SRAM data");
                Equal(0xdeadbeef, Read(DMAScratch + 4), "a faulting source beat leaves the destination unchanged");
                Equal(1, Read(LowerErrorCounter), "the corrected DMA beat increments the SRAM_L count");
                Equal(0, Read(UpperErrorCounter), "the uncorrectable DMA beat does not increment the SRAM_U count");
                Equal(LowerWord, Read(LowerErrorAddress), "EMU captures the corrected DMA source address");
                Equal(UpperWord, Read(UpperErrorAddress), "EMU captures the uncorrectable DMA source address");
                Equal(LowerBank | NonCorrectableUpper, Read(InterruptFlags), "both DMA reads reach the EMU");
                Equal(ErrorIRQ, Read(NvicPending) & ErrorIRQ, "EMU IRQ44 is pending after a DMA-originated ECC fault");
                Equal(0, Read(DMADone), "partially transferred descriptor is incomplete");
                Equal(0, Read(DMAComplete), "the DMA completion interrupt stays clear");
                Equal(DMAChannelBit, Read(DMAErrors), "DMA records the failing channel");
                Equal(DMAErrorValid | DMASourceBusError | DMAChannel, Read(DMAErrorStatus), "DMA records the source-bus failure");
                Equal(UpperWord, Read(DMADescriptor), "DMA retains the faulting source position");
                Equal(DMAScratch + 4, Read(DMADescriptor + 0x10), "DMA retains the incomplete destination position");
                Expect(dma.ErrorIRQ.IsSet, "DMA error output is asserted");
                Equal(DMAErrorIRQ, Read(NvicPendingFirst) & DMAErrorIRQ, "DMA IRQ16 is pending independently of the EMU");

                Write(DMAErrors, DMAChannelBit);
                Expect(!dma.ErrorIRQ.IsSet, "DMA flag clear lowers the DMA output");
                Equal(LowerBank | NonCorrectableUpper, Read(InterruptFlags), "clearing DMA does not clear the EMU");
                Write(ChannelEnable, 0);
                Equal(UpperData, Read(UpperWord), "DMA fault injection leaves source SRAM unchanged");
                StartDMA(UpperWord, DMAScratch + 4, 4);
                Equal(UpperData, Read(DMAScratch + 4), "the DMA can retry after disarming injection");
                Equal(DMAChannelBit, Read(DMADone), "the retry completes the descriptor");
                ResetDMAAndEMU();
            }

            public void CheckDMAFaultDuringReload()
            {
                const uint nextDescriptor = 0x20000100, faultingWord = nextDescriptor + 0x10;
                Write(nextDescriptor, UpperNeighbor);
                Write(nextDescriptor + 4, 0x02020004);
                Write(nextDescriptor + 8, 4);
                Write(nextDescriptor + 0xc, 0);
                Write(faultingWord, DMAScratch + 4);
                Write(nextDescriptor + 0x14, 0x10004);
                Write(nextDescriptor + 0x18, 0);
                Write(nextDescriptor + 0x1c, 0x18000);

                Write(UpperInjectAddress, faultingWord);
                Write(UpperDataBits, 3);
                Write(ChannelEnable, UpperBank);
                Write(GlobalEnable, 1);
                Write(DMAErrorEnable, DMAChannelBit);
                Write(DMAScratch, 0);
                StartDMA(LowerWord, DMAScratch, 4, nextDescriptor);

                Equal(LowerData, Read(DMAScratch), "payload transfers before the descriptor fetch");
                Equal(NonCorrectableUpper, Read(InterruptFlags), "EMU reports the descriptor-word fault");
                Equal(faultingWord, Read(UpperErrorAddress), "EMU captures the specific faulting descriptor word");
                Equal(DMAErrorValid | DMASourceBusError | DMAChannel, Read(DMAErrorStatus), "DMA recognizes descriptor fetch error");
                Equal(DMADescriptorReload, Read(DMADescriptor + 0x1c) & DMADescriptorReload, "a failed fetch leaves the old control in place");
                Equal(LowerWord + 4, Read(DMADescriptor), "the preceding words from the new CTS are not committed");
                Equal(DMAScratch + 4, Read(DMADescriptor + 0x10), "the old CTS retains its completed destination position");
                Equal(0, Read(DMAComplete), "the failed reload does not report completion");
                ResetDMAAndEMU();
            }

            private void ResetDMAAndEMU()
            {
                dma.Reset();
                Write(NvicPendingClearFirst, DMAErrorIRQ | DMAChannelBit);
                Write(InterruptFlags, LowerBank | NonCorrectableUpper);
                Write(ClockControl, 3);
                Write(ClockControl, 1);
            }

            private void StartDMA(uint source, uint destination, uint byteCount, uint nextDescriptor = 0)
            {
                ConfigureDMA(source, destination, byteCount, nextDescriptor);
                Write(DMAStart, DMAChannelBit);
            }

            private void ConfigureDMA(uint source, uint destination, uint byteCount, uint nextDescriptor = 0)
            {
                Write(DMADescriptor, source);
                Write(DMADescriptor + 4, 0x02020004); // 32-bit widths with the source advancing per word.
                Write(DMADescriptor + 8, byteCount);
                Write(DMADescriptor + 0x10, destination);
                Write(DMADescriptor + 0x14, 0x10004); // Single minor loop, with destination incrementing per word.
                Write(DMADescriptor + 0x18, nextDescriptor);
                Write(DMADescriptor + 0x1c, 0x18000 | (nextDescriptor == 0 ? 0 : DMADescriptorReload));
            }

            public void CheckInterruptMonitor()
            {
                const uint monitorClock = 0x4007d1c4, monitorControl = 0x40071000, monitor0 = monitorControl + 0x10;
                const uint monitorEnabled = 1u << 31, emuIRQ = 44;
                const int monitorIRQ = 158;
                var monitor = (YuntuINTM)machine["sysbus.intm"];
                Write(monitorClock, 1);
                Write(monitor0, monitorEnabled | emuIRQ);
                Write(monitor0 + 4, 11); // IRQ158 follows IRQ44 by 12 slow-bus cycles at 24 MHz.
                Write(monitorControl, 1);
                Write(ClockControl, 1);
                Write(LowerWord, LowerData);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(InterruptEnable, LowerBank);
                Write(ChannelEnable, LowerBank);
                Write(GlobalEnable, 1);
                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                Write(ResultAddress, 0);
                cpu.VectorTableOffset = VectorTable;
                // The load at 500 ns starts the monitor. Only SRAM stores follow at 900 and 1100 ns.
                cpu.AssembleBlock(ThumbCode, $@"
movw r0, #{LowerWord & 0xffff}
movt r0, #{LowerWord >> 16}
movw r1, #{ResultAddress & 0xffff}
movt r1, #{ResultAddress >> 16}
movs r2, #1
ldr.n r3, [r0]
nop
nop
nop
str.n r2, [r1]
adds r2, #1
str.n r2, [r1]
wfi
b .");
                var start = machine.ClockSource.CurrentValue.Ticks;
                ulong? overflowAt = null;
                uint marker = 0;
                void RecordOverflow(bool high)
                {
                    if(high)
                    {
                        overflowAt = machine.ClockSource.CurrentValue.Ticks - start;
                        marker = Read(ResultAddress);
                    }
                }
                monitor.IRQ.AddStateChangedHook(RecordOverflow);
                try
                {
                    RunAndCheckErrorIRQ(cpu, 3, (500, true));
                }
                finally
                {
                    monitor.IRQ.RemoveStateChangedHook(RecordOverflow);
                }
                Expect(overflowAt == 1_000 && marker == 1,
                    $"Expected IRQ158 at 1000 ns between SRAM stores, got {overflowAt} ns with marker {marker}");
                Equal(2, Read(ResultAddress), "the guest completes the second store after INTM overflow");
                Equal(LowerData, (uint)cpu.GetRegister(3).RawValue, "the guest receives the corrected word");
                Equal(1, Read(LowerErrorCounter), "the monitored load causes exactly one correction");
                Equal(ErrorIRQ, Read(NvicPending) & ErrorIRQ, "IRQ44 remains pending while masked");
                Equal(1, Read(monitor0 + 12), "INTM latches the threshold crossing on channel zero");
                Expect((Read(NvicPendingFirst + monitorIRQ / 32 * 4) & (1u << (monitorIRQ % 32))) != 0,
                    "the INTM overflow pends IRQ158 in the NVIC");
            }

            public void CheckCPUCorrectionTiming()
            {
                Write(ClockControl, 1);
                Write(LowerWord, LowerData);
                Write(UpperWord, UpperData);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(UpperInjectAddress, UpperWord);
                Write(UpperDataBits, 1);
                Write(InterruptEnable, BothBanks);
                Write(ChannelEnable, BothBanks);
                Write(GlobalEnable, 1);
                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
movw r0, #{LowerWord & 0xffff}
movt r0, #{LowerWord >> 16}
movw r1, #{InterruptFlags & 0xffff}
movt r1, #{InterruptFlags >> 16}
movs r2, #{LowerBank}
ldr.n r3, [r0]
nop
str.n r2, [r1]
nop
nop
ldr.n r4, [r0]
nop
str.n r2, [r1]
movs r2, #{BothBanks}
ldmia.w r0!, {{r5, r6}}
ldr.n r7, [r1]
nop
str.n r2, [r1]
wfi
b .");
                // Each instruction costs 100 ns, including the LDMIA spanning both SRAM banks.
                RunAndCheckErrorIRQ(cpu, 3, (500, true), (700, false), (1_000, true), (1_200, false),
                    (1_400, true), (1_700, false));
                Equal(LowerData, (uint)cpu.GetRegister(3).RawValue, "first SRAM_L load returns the corrected word");
                Equal(LowerData, (uint)cpu.GetRegister(4).RawValue, "second SRAM_L load returns the corrected word");
                Equal(LowerData, (uint)cpu.GetRegister(5).RawValue, "LDMIA corrects the last SRAM_L word");
                Equal(UpperData, (uint)cpu.GetRegister(6).RawValue, "LDMIA corrects the first SRAM_U word");
                Equal(UpperNeighbor, (uint)cpu.GetRegister(0).RawValue, "LDMIA advances the base by two words");
                Equal(BothBanks, (uint)cpu.GetRegister(7).RawValue, "guest reads both correction flags after LDMIA");
                Equal(3, Read(LowerErrorCounter), "two LDRs and one LDMIA count exactly three SRAM_L corrections");
                Equal(1, Read(UpperErrorCounter), "LDMIA counts exactly one SRAM_U correction");
                Equal(0, Read(InterruptFlags), "the final guest W1C clears both flags");
            }

            public void CheckCPUReadErrors()
            {
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(UpperInjectAddress, UpperWord);
                Write(UpperDataBits, 3);
                Write(InterruptEnable, NonCorrectableUpper);
                Write(NvicPendingClear, ErrorIRQ);

                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                Write(VectorTable + 5 * 4, BusFaultHandler | 1);
                // Fill the native SRAM TLB before arming injection through the guest's EMU MMIO.
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, =0xe000ed24
ldr r1, [r0]
orr r1, r1, #(1 << 17)
str r1, [r0]
ldr r4, ={LowerWord}
ldr r5, ={ResultAddress}
ldr r3, [r4]
str r3, [r5, #16]
ldr r0, ={LowerErrorCounter}
ldr r3, [r0]
str r3, [r5, #20]
ldr r0, ={ChannelEnable}
movs r1, #{BothBanks}
str r1, [r0]
ldr r0, ={GlobalEnable}
movs r1, #1
str r1, [r0]
ldr r3, [r4]
str r3, [r5]
ldr r2, ={UpperWord}
ldr r3, [r2]
b .
");
                cpu.AssembleBlock(BusFaultHandler, $@"
ldr r0, ={ResultAddress}
mrs r1, ipsr
str r1, [r0, #4]
ldr r1, ={NvicPending}
ldr r2, [r1]
str r2, [r0, #28]
ldr r1, =0xe000ed28
ldr r2, [r1]
str r2, [r0, #8]
ldr r1, =0xe000ed38
ldr r2, [r1]
str r2, [r0, #12]
wait_for_reset:
ldr r1, [r0, #24]
cmp r1, #0
beq wait_for_reset
ldr r1, =0xe000ed0c
ldr r2, =0x05fa0004
str r2, [r1]
b .
");
                cpu.VectorTableOffset = VectorTable;
                // Only NCIF1 is unmasked. Twenty instructions precede the faulting SRAM_U LDR at 10 MIPS.
                RunAndCheckErrorIRQ(cpu, 5, (2_000, true));
                Equal(LowerData, Read(ResultAddress + 16), "unarmed Cortex-M load fills the native SRAM TLB");
                Equal(0, Read(ResultAddress + 20), "the unarmed load leaves the correction count clear");
                Equal(LowerData, Read(ResultAddress), "same Cortex-M load receives the corrected word after arming");
                Equal(1, Read(LowerErrorCounter), "guest arming invalidates the warm TLB and counts exactly one corrected read");
                Equal(5, Read(ResultAddress + 4), "uncorrectable Cortex-M load enters the BusFault handler");
                Equal(ErrorIRQ, Read(ResultAddress + 28) & ErrorIRQ, "BusFault handler observes pending IRQ44 in NVIC ISPR1");
                Equal(0x8200, Read(ResultAddress + 8) & 0xff00, "CFSR records a precise BusFault with a valid address");
                Equal(UpperWord, Read(ResultAddress + 12), "BFAR contains the uncorrectable load address");
                Equal(LowerBank | NonCorrectableUpper, Read(InterruptFlags), "single and double errors latch distinct flags");
                Equal(UpperWord, Read(UpperErrorAddress), "SRAM_U captures the uncorrectable load address");
                Equal(0, Read(UpperErrorCounter), "uncorrectable load does not increment the correction count");
                Equal(ErrorIRQ, Read(NvicPending) & ErrorIRQ, "uncorrectable load pends IRQ44");
                Write(ChannelEnable, 0);
                Equal(UpperData, Read(UpperWord), "fault injection leaves the SRAM_U backing word unchanged");
            }

            private void RunAndCheckErrorIRQ(IPeripheral initiator, ulong microseconds, params (ulong Time, bool High)[] expected)
            {
                var emu = (YuntuEMU)machine["sysbus.emu"];
                var originalMips = cpu.PerformanceInMips;
                var edges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                var correctSource = true;
                void RecordIRQ(bool high)
                {
                    correctSource &= bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, initiator);
                    edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                }
                emu.IRQ.AddStateChangedHook(RecordIRQ);
                try
                {
                    cpu.PerformanceInMips = 10;
                    cpu.IsHalted = false;
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));
                }
                finally
                {
                    cpu.IsHalted = true;
                    emu.IRQ.RemoveStateChangedHook(RecordIRQ);
                    cpu.PerformanceInMips = originalMips;
                }
                Expect(edges.SequenceEqual(expected),
                    $"Expected IRQ44 edges (ns, high) {string.Join(", ", expected)}, got {string.Join(", ", edges)}");
                Expect(correctSource, $"every IRQ44 edge must originate from {initiator.GetType().Name}");
            }

            public void CheckSystemResetFlags()
            {
                void HaltOnReset(IMachine _) => cpu.IsHalted = true;
                machine.MachineReset += HaltOnReset;
                try
                {
                    Write(ResetStatus, Read(ResetStatus));
                    Write(ResultAddress + 24, 1); // Let the guest BusFault handler issue SYSRESETREQ.
                    cpu.IsHalted = false;
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(250u));
                    Equal(0x100, Read(ResetStatus), "guest SYSRESETREQ sets RSSR.SW");
                    Equal(0, Read(GlobalEnable), "system software reset clears GEN");
                    Equal(LowerBank | NonCorrectableUpper, Read(InterruptFlags), "system software reset retains SCIF and NCIF");
                    Write(InterruptFlags, NonCorrectableUpper);
                    Equal(LowerBank, Read(InterruptFlags), "clearing NCIF preserves SCIF");

                    machine.Reset();
                    Equal(1, Read(ResetStatus), "cold reset sets RSSR.POR_LVD");
                    Equal(0, Read(InterruptFlags), "cold reset clears retained ECC flags");
                }
                finally
                {
                    machine.MachineReset -= HaltOnReset;
                }
            }

            public void ArmForSnapshot()
            {
                Write(ClockControl, 1);
                Write(LowerWord, LowerData);
                Write(LowerInjectAddress, LowerWord);
                Write(LowerDataBits, 1);
                Write(InterruptEnable, LowerBank);
                Write(ChannelEnable, LowerBank);
                Write(GlobalEnable, 1);

                Write(VectorTable, StackPointer);
                Write(VectorTable + 4, ThumbCode | 1);
                Write(ResultAddress, 0);
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={LowerWord}
ldr r1, [r0]
ldr r0, ={ResultAddress}
str r1, [r0]
b .
");
                cpu.VectorTableOffset = VectorTable;
            }

            public void CheckAfterRestore()
            {
                Equal(1, Read(ChannelEnable), "snapshot retains channel enable");
                Equal(0, Read(LowerErrorCounter), "no guest read before snapshot");
                RunAndCheckErrorIRQ(cpu, 3, (100, true));
                Equal(LowerData, Read(ResultAddress), $"restored guest receives corrected data (PC=0x{cpu.PC.RawValue:x}, count={Read(LowerErrorCounter)})");
                Equal(1, Read(LowerErrorCounter), "snapshot restores the CPU access route for the armed page");
                Equal(ErrorIRQ, Read(NvicPending) & ErrorIRQ, "restored guest access pends EMU IRQ");
            }

            private uint Read(uint address) => bus.ReadDoubleWord(address);
            private void Write(uint address, uint value) => bus.WriteDoubleWord(address, value);

            private static void Equal(uint expected, uint actual, string description)
            {
                Expect(expected == actual, $"{description}: expected 0x{expected:x8}, got 0x{actual:x8}");
            }

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException(description);
                }
            }

            private const uint BaseAddress = 0x40072000;
            private const uint ClockControl = 0x4007d000 + 114 * 4;
            private const uint GlobalEnable = BaseAddress, ChannelEnable = BaseAddress + 4;
            private const uint LowerInjectAddress = BaseAddress + 0x10, LowerDataBits = BaseAddress + 0x18;
            private const uint UpperInjectAddress = BaseAddress + 0x20, UpperCheckBits = BaseAddress + 0x24;
            private const uint UpperDataBits = BaseAddress + 0x28;
            private const uint InterruptEnable = BaseAddress + 0x100, InterruptFlags = BaseAddress + 0x104;
            private const uint LowerErrorAddress = BaseAddress + 0x110, LowerErrorSyndrome = BaseAddress + 0x114;
            private const uint LowerErrorCounter = BaseAddress + 0x118;
            private const uint UpperErrorAddress = BaseAddress + 0x120, UpperErrorCounter = BaseAddress + 0x128;
            private const uint LowerBank = 1, UpperBank = 2, BothBanks = LowerBank | UpperBank;
            private const uint NonCorrectableUpper = UpperBank << 16;
            private const uint ResetStatus = 0x4007f000;
            private const uint DMABase = 0x40008000, DMAChannel = 3, DMAChannelBit = 1u << (int)DMAChannel;
            private const uint DMAClockGate = 0x4007d020;
            private const uint DMAComplete = DMABase + 4, DMAErrors = DMABase + 0xc;
            private const uint DMAErrorEnable = DMABase + 0x10, DMAErrorStatus = DMABase + 0x14;
            private const uint DMAStart = DMABase + 0x20, DMADone = DMABase + 0x24;
            private const uint DMADescriptor = DMABase + 0x400 + DMAChannel * 0x20, DMASourceBusError = 1u << 9;
            private const uint DMADescriptorReload = 1u << 6, DMAErrorValid = 1u << 31;
            private const uint NvicPendingFirst = 0xe000e200, NvicPendingClearFirst = 0xe000e280, DMAErrorIRQ = 1u << 16;
            private const uint DMAScratch = 0x20000020;
            private const uint NvicPending = 0xe000e204, NvicPendingClear = 0xe000e284, ErrorIRQ = 1u << (44 - 32);
            private const uint LowerWord = 0x1ffffffc, UpperWord = 0x20000000, UpperNeighbor = 0x20000004;
            private const uint LowerData = 0x12345678, UpperData = 0xda5afb12, NeighborData = 0x9876ffff;
            // Keep the guest outside both injected pages at the SRAM_L/SRAM_U boundary.
            private const uint VectorTable = 0x20001000, ThumbCode = VectorTable + 0x400, BusFaultHandler = ThumbCode + 0x100;
            private const uint ResultAddress = ThumbCode + 0x200, StackPointer = VectorTable + 0x1000;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuNVIC nvic;
            private readonly YuntuCortexM cpu;
            private readonly YuntuDMA dma;
        }
    }
}
