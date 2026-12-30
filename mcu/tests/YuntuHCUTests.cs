using System;
using System.Buffers.Binary;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode
{
    public static class YuntuHCUTests
    {
        public static void CheckYuntuHCURegisters(this IMachine machine)
            => Check(machine, fixture => fixture.CheckRegistersAndPublicVectors(), "HCU FIFO, AES and SHA checks passed");

        public static void CheckYuntuHCUGuestGateFault(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestGateFault((CortexM)machine["sysbus.cpu"]),
                "HCU guest register access requires the IPC103 bus clock");

        public static void CheckYuntuHCUGuestCommandDeadline(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestCommandDeadline((YuntuCortexM)machine["sysbus.cpu"]),
                "HCU completion IRQ follows the guest command deadline");

        public static void CheckYuntuHCUCCM(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCCM(), "HCU CCM RFC 3610 vector and altered-AAD rejection passed");

        public static void CheckYuntuHCUUpdateCMAC(this IMachine machine)
            => Check(machine, fixture => fixture.CheckUpdateCMAC(), "HCU update-sized CMAC accepts the matching payload and rejects altered data");

        public static void CheckYuntuHCUSM4(this IMachine machine)
            => Check(machine, fixture => fixture.CheckSM4(), "HCU SM4-ECB standard vector passed in both directions");

        public static void CheckYuntuHCUKeyLoad(this IMachine machine)
            => Check(machine, fixture => fixture.CheckKeyLoad(), "EFM slot transfer to HCU verified");

        public static void CheckYuntuHCUKeyLoad(this IMachine machine, string nvrPath)
            => Check(machine, fixture => fixture.CheckKeyLoad(nvrPath), "EFM slot transfer to HCU verified");

        public static void CheckYuntuHCUMissingNVR(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMissingNVR(), "Missing HCU NVR reported without replacing the loaded key");

        private static void Check(IMachine machine, Action<HCUFixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            var fixture = new HCUFixture(machine);
            checks(fixture);
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private sealed class HCUFixture
        {
            public HCUFixture(IMachine machine)
            {
                bus = machine.SystemBus;
                hcu = (YuntuHCU)machine["sysbus.hcu"];
                efm = (YuntuEFM)machine["sysbus.efm"];
                bus.WriteDoubleWord(ClockGate, 1);
            }

            public void CheckGuestGateFault(CortexM cpu)
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const ulong messageLength = HCUBase + Length, faultStatus = 0xe000ed28;
                const uint initial = 16, replacement = 32, unread = 0xa5;
                Write(Length, initial);
                bus.WriteDoubleWord(ClockGate, 0);
                Equal(0, bus.ReadDoubleWord(ClockGate), "IPC103 starts closed");
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 12, handler | 1);
                bus.WriteDoubleWord(results, 0);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={messageLength}
movs r1, #{unread}
ldr.n r1, [r0]
ldr r2, ={results}
str r1, [r2, #12]
ldr r3, ={ClockGate}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #16]
movs r1, #{replacement}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #20]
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
                RunFor(1000);

                Equal(3, bus.ReadDoubleWord(results), "a load from HCU.MSGADL with IPC103 closed raises HardFault");
                Equal(0x8200, bus.ReadDoubleWord(results + 4) & 0xff00, "the BusFault is precise and records its address");
                Equal((uint)messageLength, bus.ReadDoubleWord(results + 8), "BFAR identifies HCU.MSGADL");
                Equal(unread, bus.ReadDoubleWord(results + 12), "the faulting load leaves its destination register unchanged");
                Equal(1, bus.ReadDoubleWord(ClockGate), "only the HCU bus clock is enabled");
                Equal(initial, bus.ReadDoubleWord(results + 16), "reopening the gate exposes the retained message length");
                Equal(replacement, bus.ReadDoubleWord(results + 20), "the guest can write and read HCU.MSGADL with the bus clock");
            }

            public void CheckGuestCommandDeadline(YuntuCortexM cpu)
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const int hcuInterrupt = 157;
                const ulong nvicEnable = 0xe000e100 + 4 * (hcuInterrupt / 32);
                cpu.IsHalted = true;
                cpu.PerformanceInMips = 10;
                WriteHex(HCUBase + Key, AesKey);
                Write(Control, 0x12);
                Write(Length, 16);
                Write(IRQEnable, Done);
                Feed(AesPlaintext);

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + (16 + hcuInterrupt) * 4, handler | 1);
                bus.WriteDoubleWord(nvicEnable, 1u << (hcuInterrupt % 32));
                for(var offset = 0u; offset <= 24; offset += 4)
                {
                    bus.WriteDoubleWord(results + offset, 0);
                }

                // Keep the GO store and both observations in one translated block. At 10 MIPS,
                // the stores fall on either side of the 96-cycle deadline on the 48 MHz fast bus.
                var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);
                var commandBoundary = native ? "nop" : "b.n write_go";
                cpu.AssembleBlock(entry, $@"
ldr r4, =0x{HCUBase:x}
ldr r6, =0x{results:x}
movs r5, #1
.rept 47
nop
.endr
{commandBoundary}
write_go:
str r5, [r4]
movs r0, #1
str r0, [r6]
.rept 11
nop
.endr
movs r0, #2
str r0, [r6]
.rept 9
nop
.endr
movs r0, #3
str r0, [r6, #4]
wfi
b .");
                cpu.AssembleBlock(handler, $@"
ldr r0, [r6]
str r0, [r6, #8]
ldr r0, [r6, #4]
str r0, [r6, #12]
ldr r0, [r4]
str r0, [r6, #16]
ldr r0, [r4, #{Status}]
str r0, [r6, #20]
ldr r0, [r6, #24]
adds r0, #1
str r0, [r6, #24]
str r5, [r4, #{Status}]
bx lr");
                cpu.VectorTableOffset = vectors;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(25);
                cpu.IsHalted = true;

                Equal(3, bus.ReadDoubleWord(results + 4), "Thread resumes and commits the store after completion");
                Equal(2, bus.ReadDoubleWord(results + 8), "The HCU IRQ observes the store before the block deadline");
                Equal(0, bus.ReadDoubleWord(results + 12), "The HCU IRQ precedes the store after the block deadline");
                Equal(0, bus.ReadDoubleWord(results + 16), "The completion IRQ sees GO clear");
                Equal(Done, bus.ReadDoubleWord(results + 20) & Done, "The completion IRQ sees DONE set");
                Equal(1, bus.ReadDoubleWord(results + 24), "The guest services the completion interrupt once");
                Expect(!hcu.IRQ.IsSet, "The guest clears the completion IRQ via W1C");
                ExpectOutput(AesCiphertext, "Guest-started AES-ECB block");
            }

            public void CheckRegistersAndPublicVectors()
            {
                CheckResetAndClockGating();
                CheckInterruptWriteWhileBusy();
                CheckFifoHalfwordSwap();
                CheckAES192();
                CheckCipherAndCmacModes();
                CheckTruncatedCMAC();
                CheckCTRCounter();
                CheckStreamingSha256();
                CheckHashAndFifo();
                CheckIndependentFifoResets();
                CheckFifoLevelInterrupts();
                CheckOutputWatermark();
                CheckDma();
                CheckSimultaneousDmaRequests();
                CheckFractionalClockDeadline();
            }

            private void CheckResetAndClockGating()
            {
                const int hcuInterrupt = 157;
                const ulong nvicPending = 0xe000e200 + 4 * (hcuInterrupt / 32);
                const ulong nvicClearPending = 0xe000e280 + 4 * (hcuInterrupt / 32);
                const uint hcuPending = 1u << (hcuInterrupt % 32);
                const uint resetStatus = 0x8504, outputUnderflow = 1u << 12;
                const uint clockEnabled = 1, softwareReset = 2;

                Equal(resetStatus, Read(Status), "HCU reset status");
                Equal(0x40004, Read(0x14), "HCU reset FIFO counts");
                bus.WriteDoubleWord(ClockGate, clockEnabled | softwareReset);
                Equal(0, Read(OutputFifo), "OFDAT returns zero while IPC holds the HCU in reset");
                Equal(resetStatus, Read(Status), "reading OFDAT during IPC reset preserves the reset status");
                bus.WriteDoubleWord(ClockGate, clockEnabled);
                Write(IRQEnable, outputUnderflow);
                Equal(resetStatus, Read(Status), "releasing IPC reset leaves no output underflow");
                Expect(!hcu.IRQ.IsSet && (bus.ReadDoubleWord(nvicPending) & hcuPending) == 0,
                    "reading OFDAT during IPC reset leaves no pending underflow IRQ");

                Equal(0, Read(OutputFifo), "reading the enabled but empty output FIFO returns zero");
                Equal(resetStatus | outputUnderflow, Read(Status), "reading the enabled but empty FIFO flags underflow");
                Expect(hcu.IRQ.IsSet, "an ordinary underflow asserts the enabled IRQ");
                Write(Status, outputUnderflow);
                bus.WriteDoubleWord(nvicClearPending, hcuPending);

                var demoKey = new uint[] { 0x2b7e1516, 0x28aed2a6, 0xabf71588, 0x09cf4f3c };
                for(var i = 0; i < demoKey.Length; i++)
                {
                    Write(Key + 4 * (ulong)i, demoKey[i]);
                }
                Equal(0, Read(Key), "key readback");
                Write(IRQEnable, 1);
                Start(0x12, 16);
                Expect(Read(Operation) == 1 && !hcu.IRQ.IsSet, "operation starts and waits for input");
                RunFor();
                Expect(Read(Operation) == 1 && (Read(Status) & Done) == 0, "operation remains busy with an empty input FIFO");
                Feed("e2bec16b969f402e117e3de92a179373");
                RunFor(1);
                bus.WriteDoubleWord(ClockGate, 0);
                RunFor();
                Expect(Read(Operation) == 1 && !hcu.IRQ.IsSet, "clock gate freezes operation");
                bus.WriteDoubleWord(ClockGate, 1);
                RunFor();
                Expect(Read(Operation) == 0 && hcu.IRQ.IsSet, "operation completes after reopening the gate");
                ExpectOutput("84578dc48816bbf618acf6a113b4daee", "Yuntu SDK AES-ECB vector");
                Write(Status, Done);
                Expect(!hcu.IRQ.IsSet, "W1C clears the IRQ");
            }

            private void CheckInterruptWriteWhileBusy()
            {
                WriteHex(HCUBase + Key, AesKey);
                Write(Watermark, 0x40003);
                Write(IRQEnable, InputWatermark | Done);
                Start(0x12, 16);
                Expect(hcu.IRQ.IsSet, "input watermark requests data when the operation starts");

                Write(IRQEnable, 0);
                Equal(InputWatermark | Done, Read(IRQEnable), "INTE is locked while GO is set");
                Expect(hcu.IRQ.IsSet, "a busy INTE write does not drop the input IRQ");

                Feed(AesPlaintext);
                Expect(!hcu.IRQ.IsSet, "filling the input FIFO drops the input IRQ");
                RunFor();
                Expect(Read(Operation) == 0 && hcu.IRQ.IsSet, "completion makes INTE writable again");
                ExpectOutput(AesCiphertext, "AES block after busy INTE write");
                Write(IRQEnable, 0);
                Expect(!hcu.IRQ.IsSet, "the interrupt handler can mask the IRQ after completion");
                Write(Status, Done);
                Write(Watermark, 0x40004);
            }

            private void CheckFifoHalfwordSwap()
            {
                const uint encryptEcb = 0x12, swapHalfwords = 1u << 2;
                // The SDK names DATSWP=1 halfword swapping. The bus words use swapped
                // halves of the AES-128 plaintext and ciphertext with the same key.
                const string swappedPlaintext = "bee26bc19f962e407e11e93d172a7393";
                const string swappedCiphertext = "7bb43ad736600d7acaf3a89eef972466";

                WriteHex(HCUBase + Key, AesKey);
                Start(encryptEcb | swapHalfwords, 16);
                Feed(swappedPlaintext);
                RunFor();
                Equal(Done, Read(Status) & Done, "AES-ECB completes with DATSWP=1");
                ExpectOutput(swappedCiphertext, "DATSWP=1 swaps halves of each word at IFDAT and OFDAT");
            }

            private void CheckAES192()
            {
                const uint encryptEcb = 0x12, keyLength192 = 1u << 8;
                // The SDK loads only KEY0 through KEY5 for AES-192.
                Write(Key + 24, 0x12345678);
                Write(Key + 28, 0x89abcdef);
                WriteHex(HCUBase + Key, "000102030405060708090a0b0c0d0e0f1011121314151617");

                Start(encryptEcb | keyLength192, 16);
                Feed("00112233445566778899aabbccddeeff");
                RunFor();
                Equal(Done, Read(Status) & Done, "AES-ECB completes with KEYLEN=1");
                ExpectOutput("dda97ca4864cdfe06eaf70a0ec0d7191", "AES-192 uses the six words selected by KEYLEN");
            }

            private void CheckCipherAndCmacModes()
            {
                const string iv = "000102030405060708090a0b0c0d0e0f";
                const string cbc = "7649abac8119b246cee98e9b12e9197d";
                WriteHex(HCUBase + Key, AesKey);
                WriteHex(HCUBase + IV, iv);
                Start(0x1012, 16);
                Feed(AesPlaintext);
                RunFor();
                ExpectOutput(cbc, "AES-CBC encrypt");
                WriteHex(HCUBase + IV, iv);
                Start(0x1010, 16);
                Feed(cbc);
                RunFor();
                ExpectOutput(AesPlaintext, "AES-CBC decrypt");

                Start(0x64012, 16);
                Feed(AesPlaintext);
                RunFor();
                Expect(Read(Operation) == 0 && (Read(Status) & Done) != 0, "CMAC START completes");
                Start(0x44012, 16);
                Feed("ae2d8a571e03ac9c9eb76fac45af8e51");
                RunFor();
                Start(0x54012, 8);
                Feed("30c81c46a35ce411");
                RunFor();
                ExpectBlockPrefix(Tag, 4, "dfa66747de9ae63030ca32611497c827", "CMAC across START, MIDDLE and END");

                WriteHex(HCUBase + Tag, "bb1d6929e95937287fa37d129b756746");
                Start(0x34010, 0);
                RunFor();
                Equal(3, Read(Status) & 3, "CMAC verifies the expected tag");
                Write(Status, Done);
                Equal(2, Read(Status) & 3, "W1C retains CMAC match result");
                Write(Tag, 0);
                Start(0x34010, 0);
                RunFor();
                Equal(1, Read(Status) & 3, "CMAC rejects altered tag");
            }

            private void CheckTruncatedCMAC()
            {
                const uint authorizeCmac = 0x74010, tagLength = 9u << 24;
                WriteHex(HCUBase + Key, AesKey);

                // The nine-byte tag ends partway through AESMAC2. The tenth byte is deliberately different.
                WriteHex(HCUBase + Tag, "bb1d6929e95937287fff000000000000");
                Start(authorizeCmac | tagLength, 0);
                RunFor();
                Equal(Done | MacValid, Read(Status) & (Done | MacValid), "MACLEN=9 ignores a mismatch in the tenth byte");

                Write(Tag + 8, 0x0000ff7e);
                Start(authorizeCmac | tagLength, 0);
                RunFor();
                Equal(Done, Read(Status) & (Done | MacValid), "MACLEN=9 rejects a mismatch in the ninth byte");
            }

            private void CheckCTRCounter()
            {
                const uint encryptCtr = 0x2012, saveContext = 1u << 18;
                const string initialCounter = "f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff";
                const string savedCounter = "f0f1f2f3f4f5f6f7f8f9fafbfcfdff00";

                WriteHex(HCUBase + Key, AesKey);
                WriteHex(HCUBase + Counter, initialCounter);
                Start(encryptCtr | saveContext, 16);
                Feed(AesPlaintext);
                RunFor();
                ExpectOutput("874d6191b620e3261bef6864990db6ce", "AES-CTR first block");
                ExpectBlockPrefix(Counter, 4, savedCounter, "CS saves the counter after the carry");

                // The SDK accepts a null CV pointer and leaves AESCV untouched for the next command.
                Start(encryptCtr, 16);
                Feed("ae2d8a571e03ac9c9eb76fac45af8e51");
                RunFor();
                ExpectOutput("9806f66b7970fdff8617187bb9fffdff", "AES-CTR continues from the saved counter");
                ExpectBlockPrefix(Counter, 4, savedCounter, "CS=0 preserves the stored counter");
            }

            private void CheckStreamingSha256()
            {
                const uint sha256 = 0x1032, start = 1u << 17, end = 1u << 16, saveContext = 1u << 18;
                const uint firstLength = 64, finalLength = 3, outputEmpty = 1u << 8;

                // The ME0 SDK sets MSGTOT once and puts each command length in both MSGADL fields.
                Write(MessageInfo, firstLength + finalLength);
                Start(sha256 | start | saveContext, (firstLength << 16) | firstLength);
                Feed("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
                RunFor();
                Equal(1, Read(Operation), "SHA-256 START waits for all 64 bytes");
                Feed("202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f");
                RunFor();
                Equal(Done | outputEmpty, Read(Status) & (Done | outputEmpty), "SHA-256 START saves context without publishing a digest");
                Equal(0, Read(Operation), "SHA-256 START releases GO at the command boundary");

                Start(sha256 | end | saveContext, (finalLength << 16) | finalLength);
                Feed("616263");
                RunFor();
                Equal(Done, Read(Status) & (Done | outputEmpty), "SHA-256 END publishes the digest");
                ExpectOutput("eb1c9345c34c8a4911d0006df18e6ab431cb9751a49921977fdc00a24ecaffb7", "SHA-256 across START and a three-byte END");
                Write(MessageInfo, 0);
            }

            private void CheckHashAndFifo()
            {
                Start(0x31032, 3);
                Feed("616263");
                RunFor();
                ExpectOutput("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "SHA-256 of abc");
                Start(0x32032, 3);
                Feed("616263");
                RunFor();
                ExpectOutput("cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7", "SHA-384 of abc");
                Expect(Read(OutputFifo) == 0 && (Read(Status) & 0x1000) != 0, "empty output FIFO flags underflow");
                for(var i = 0; i < 9; i++)
                {
                    Write(InputFifo, 0);
                }
                Equal(0x2800, Read(Status) & 0x2800, "input FIFO flags overflow");
                Write(Control, 0xc0000000);
                Expect(Read(Control) == 0 && (Read(Status) & 0x3400) == 0x3400, "FIFO reset retains sticky error flags");
                Write(Status, 0x3001);
                Equal(0x8504, Read(Status), "W1C clears DONE and the FIFO errors");
            }

            private void CheckIndependentFifoResets()
            {
                const uint encryptEcb = 0x12, inputReset = 1u << 30, outputReset = 1u << 31;
                const uint inputEmpty = 1u << 10, outputEmpty = 1u << 8;
                const uint emptyFlags = inputEmpty | outputEmpty;

                WriteHex(HCUBase + Key, AesKey);
                Start(encryptEcb, 16);
                Feed(AesPlaintext);
                RunFor();
                Write(InputFifo, 0xfeedface);
                Equal(0, Read(Status) & emptyFlags, "both FIFOs have data before the input reset");

                Write(Control, encryptEcb | inputReset);
                Equal(encryptEcb, Read(Control), "IFSWR reads back clear");
                Equal(inputEmpty, Read(Status) & emptyFlags, "IFSWR clears only the input FIFO");
                Equal(Words(AesCiphertext)[0], Read(OutputFifo), "ciphertext survives the input FIFO reset");

                Feed(AesPlaintext);
                Write(Control, encryptEcb | outputReset);
                Equal(encryptEcb, Read(Control), "OFSWR reads back clear");
                Equal(outputEmpty, Read(Status) & emptyFlags, "OFSWR clears only the output FIFO");
                Write(Status, Done);
                Write(Operation, 1);
                RunFor();
                Equal(Done, Read(Status) & Done, "AES completes using the preserved input FIFO");
                ExpectOutput(AesCiphertext, "plaintext survives the output FIFO reset");
            }

            private void CheckFifoLevelInterrupts()
            {
                const uint inputEmpty = 1u << 10, outputFull = 1u << 9;
                const uint fifoInterrupts = inputEmpty | outputFull;

                WriteHex(HCUBase + Key, AesKey);
                Write(IRQEnable, fifoInterrupts);
                Start(0x12, 32);
                Equal(inputEmpty, Read(Status) & fifoInterrupts, "IFES is set and OFFS is clear before any data arrives");
                Expect(hcu.IRQ.IsSet, "IFEIE asserts while the input FIFO is empty");

                Feed(AesPlaintext);
                Equal(0, Read(Status) & fifoInterrupts, "neither FIFO condition holds after supplying the first input block");
                Expect(!hcu.IRQ.IsSet, "supplying input deasserts the empty FIFO IRQ");
                Feed(AesPlaintext);
                RunFor();
                Equal(Done | fifoInterrupts, Read(Status) & (Done | fifoInterrupts), "two AES blocks empty input and fill output");
                Write(Status, Done | fifoInterrupts);
                Equal(fifoInterrupts, Read(Status) & (Done | fifoInterrupts), "W1C clears DONE and preserves both read-only FIFO levels");

                Write(IRQEnable, outputFull);
                Expect(hcu.IRQ.IsSet, "OFFIE alone asserts while the output FIFO is full");
                var expected = Words(AesCiphertext);
                Equal(expected[0], Read(OutputFifo), "OFDAT returns the first ciphertext word");
                Equal(inputEmpty, Read(Status) & fifoInterrupts, "one OFDAT pop clears OFFS while input stays empty");
                Expect(!hcu.IRQ.IsSet, "the output FIFO IRQ falls after a single pop");
                Write(IRQEnable, inputEmpty);
                Expect(hcu.IRQ.IsSet, "IFEIE independently asserts after output stops being full");

                Write(IRQEnable, 0);
                Write(Control, 0xc0000000);
            }

            private void CheckOutputWatermark()
            {
                const ulong dmaRequestEnable = DmaBase + 0x18, dmaRequestStatus = DmaBase + 0x1c, dmaMux = DmaBase + 0x40;
                const uint outputWatermark = 1u << 14, outputDma = 1u << 29, outputFifoReset = 1u << 31;
                const uint outputRequest = 75, channelBit = 1;

                bus.WriteDoubleWord(DmaClockGate, 1);
                bus.WriteDoubleWord(dmaRequestEnable, 0);
                bus.WriteDoubleWord(dmaMux, outputRequest);
                Write(Control, outputFifoReset | outputDma);
                Write(IRQEnable, outputWatermark);
                Write(Watermark, 0x00010004);
                Equal(0, Read(Status) & outputWatermark, "empty output stays below a watermark of one word");
                Equal(0, bus.ReadDoubleWord(dmaRequestStatus) & channelBit, "one-word watermark leaves the output DMA request low");
                Expect(!hcu.IRQ.IsSet, "one-word watermark leaves the output IRQ low");

                Write(Watermark, 4); // OFWM=0, IFWM=4.
                Equal(outputWatermark, Read(Status) & outputWatermark, "an empty FIFO meets the zero-word output watermark");
                Equal(channelBit, bus.ReadDoubleWord(dmaRequestStatus) & channelBit, "zero-word watermark asserts the output DMA request");
                Expect(hcu.IRQ.IsSet, "zero-word watermark asserts the output IRQ");

                Write(Control, 0);
                Equal(0, bus.ReadDoubleWord(dmaRequestStatus) & channelBit, "clearing OFDMAE lowers the output DMA request");
                Expect(hcu.IRQ.IsSet, "the output watermark still drives its enabled IRQ");
                Write(IRQEnable, 0);
                Write(Watermark, 0x00040004);
            }

            private void CheckDma()
            {
                bus.WriteDoubleWord(DmaClockGate, 1);
                WriteHex(HCUBase + Key, AesKey);
                WriteHex(0x20000000, AesPlaintext);
                WriteDescriptor(0, 0x20000000, 4, (uint)(HCUBase + InputFifo), 0);
                WriteDescriptor(1, (uint)(HCUBase + OutputFifo), 0, 0x20000010, 4);
                bus.WriteDoubleWord(DmaBase + 0x40, 0x4b4a);
                bus.WriteDoubleWord(DmaBase + 0x18, 3);
                Start(0x30000012, 16);
                Equal(1, bus.ReadDoubleWord(DmaBase + 0x24), "DMA input completes while AES runs");
                RunFor();
                var expected = Words(AesCiphertext);
                for(var i = 0; i < expected.Length; i++)
                {
                    Equal(expected[i], bus.ReadDoubleWord(0x20000010UL + 4 * (ulong)i), $"DMA AES block word {i}");
                }
                Equal(3, bus.ReadDoubleWord(DmaBase + 0x24), "DMA requests 74 and 75 completed");
                Equal(0, bus.ReadDoubleWord(DmaBase + 0x0c), "AES DMA error register");
            }

            private void CheckSimultaneousDmaRequests()
            {
                const ulong dmaRequestEnable = DmaBase + 0x18, dmaDone = DmaBase + 0x24, dmaMux = DmaBase + 0x40;
                const uint scratch = 0x20000020, channels = 3;
                const uint inputDma = 1u << 28, outputDma = 1u << 29, outputWatermark = 1u << 14;
                const uint encryptEcb = 0x12, decryptEcb = 0x10;

                bus.WriteDoubleWord(dmaRequestEnable, 0);
                bus.WriteDoubleWord(dmaDone, channels);
                WriteHex(HCUBase + Key, AesKey);
                Start(encryptEcb, 16);
                Feed(AesPlaintext);
                RunFor();
                Equal(InputWatermark | outputWatermark, Read(Status) & (InputWatermark | outputWatermark),
                    "input and output FIFOs both qualify before enabling their DMA requests");

                WriteHex(scratch, "00000000000000000000000000000000");
                WriteDescriptor(0, (uint)(HCUBase + OutputFifo), 0, scratch, 4);
                WriteDescriptor(1, scratch, 4, (uint)(HCUBase + InputFifo), 0);
                bus.WriteDoubleWord(dmaMux, 0x4a4b); // Request 75 on higher-priority channel 0, request 74 on channel 1.
                bus.WriteDoubleWord(dmaRequestEnable, channels);
                Equal(0, bus.ReadDoubleWord(dmaDone) & channels, "both channels wait for the HCU request enable");

                Write(Control, decryptEcb | inputDma | outputDma);
                Equal(channels, bus.ReadDoubleWord(dmaDone) & channels, "one CR write makes both channels eligible");
                Write(Control, decryptEcb);
                Write(Status, Done);
                Write(Operation, 1);
                RunFor();
                ExpectOutput(AesPlaintext, "higher-priority egress writes ciphertext before ingress reads the shared block");
                Equal(0, bus.ReadDoubleWord(DmaBase + 0x0c), "simultaneous AES DMA requests complete without an error");
            }

            private void CheckFractionalClockDeadline()
            {
                const ulong scu = 0x4007c000, dividers = scu + 4, clockStatus = scu + 8, pllControl = scu + 0x20;
                const uint firc = 0, pll = 1, pllLocked = 1u << 5, clockStatusMask = pllLocked | 3u;
                var emulation = EmulationManager.Instance.CurrentEmulation;

                bus.WriteDoubleWord(scu, firc);
                bus.WriteDoubleWord(dividers, 0);
                RunFor(3);
                Equal(firc, bus.ReadDoubleWord(clockStatus) & 3u, "FIRC drives the fast bus at 96 MHz");
                StartBlock();
                CheckCompletion(1_000, "FIRC");

                bus.WriteDoubleWord(pllControl, 0x000f0611); // FIRC × 16 / (2 × 7), stays enabled when deselected.
                bus.WriteDoubleWord(scu, pll);
                RunFor(374);
                Equal(pllLocked | pll, bus.ReadDoubleWord(clockStatus) & clockStatusMask, "fractional PLL drives the fast bus");
                StartBlock();
                CheckCompletion(875, "fractional PLL");

                bus.WriteDoubleWord(scu, firc);
                StartBlock();
                emulation.RunFor(TimeInterval.FromNanoseconds(250)); // 24 fast-bus cycles.
                bus.WriteDoubleWord(scu, pll);
                Equal(pllLocked | pll, bus.ReadDoubleWord(clockStatus) & clockStatusMask, "the retained PLL drives the pending AES block");
                emulation.RunFor(TimeInterval.FromNanoseconds(50));
                bus.WriteDoubleWord(ClockGate, 0);
                emulation.RunFor(TimeInterval.FromNanoseconds(300));
                Expect(Read(Operation) == 1 && (Read(Status) & Done) == 0, "the AES block stays pending while its bus clock is gated");
                bus.WriteDoubleWord(ClockGate, 1);
                // The last 72 cycles take 656.25 ns on the PLL, with 50 ns already elapsed.
                CheckCompletion(607, "retimed and paused PLL");

                void StartBlock()
                {
                    hcu.Reset();
                    WriteHex(HCUBase + Key, AesKey);
                    Write(IRQEnable, Done);
                    Start(0x12, 16);
                    Feed(AesPlaintext);
                }

                void CheckCompletion(ulong deadline, string clock)
                {
                    // Verify the model's 96 fast-bus cycles per input block at either clock ratio.
                    emulation.RunFor(TimeInterval.FromNanoseconds(deadline - 1));
                    Expect(Read(Operation) == 1 && (Read(Status) & Done) == 0 && !hcu.IRQ.IsSet,
                        $"{clock} AES block is pending one nanosecond before {deadline} ns");
                    emulation.RunFor(TimeInterval.FromNanoseconds(1));
                    Expect(Read(Operation) == 0 && (Read(Status) & Done) != 0 && hcu.IRQ.IsSet,
                        $"{clock} AES block completes at {deadline} ns");
                    ExpectOutput(AesCiphertext, $"{clock} AES-ECB output");
                }
            }

            public void CheckUpdateCMAC()
            {
                const string expectedTag = "e9a03b5cd5bc2f188a62758dce71b964";
                WriteHex(HCUBase + Key, AesKey);
                WriteHex(HCUBase + Tag, expectedTag);
                Write(Watermark, 0x40003);
                bus.WriteDoubleWord(DmaClockGate, 1);
                bus.WriteDoubleWord(DmaBase + 0x40, 74);

                Equal(Done | MacValid, AuthenticateUpdatePayload(altered: false), "matching update-sized payload");
                Equal(Done, AuthenticateUpdatePayload(altered: true), "update-sized payload with an altered final chunk");
            }

            private uint AuthenticateUpdatePayload(bool altered)
            {
                const uint payloadLength = 0x7fff0, chunkSize = 0x7800;
                const uint inputAddress = 0x20000000;
                const uint cmacVerifyWithDMA = 0x10044010, first = 1 << 17, last = 1 << 16;
                for(uint offset = 0; offset < payloadLength; offset += chunkSize)
                {
                    var bytes = Math.Min(chunkSize, payloadLength - offset);
                    var finalChunk = offset + bytes == payloadLength;
                    var control = cmacVerifyWithDMA | (offset == 0 ? first : 0) | (finalChunk ? last : 0);
                    // Give each chunk distinct data while reusing one SRAM word as the DMA source.
                    var word = 0x10203040u ^ (offset / chunkSize);
                    bus.WriteDoubleWord(inputAddress, altered && finalChunk ? word ^ 1u : word);
                    bus.WriteDoubleWord(DmaBase + 0x24, 1);
                    var blocks = bytes / 16;
                    WriteDescriptor(0, inputAddress, 0, (uint)(HCUBase + InputFifo), 0, blocks);
                    Start(control, bytes);
                    bus.WriteDoubleWord(DmaBase + 0x18, 1);
                    RunFor(10 * blocks);
                    Equal(0, Read(Operation), $"CMAC command completed at offset 0x{offset:x}");
                    Equal(1, bus.ReadDoubleWord(DmaBase + 0x24), $"DMA consumed the chunk at offset 0x{offset:x}");
                    if(!finalChunk)
                    {
                        Equal(Done, Read(Status) & (Done | MacValid), $"intermediate CMAC status at offset 0x{offset:x}");
                    }
                }
                Equal(0, bus.ReadDoubleWord(DmaBase + 0x0c), "no DMA errors during CMAC validation");
                return Read(Status) & (Done | MacValid);
            }

            public void CheckCCM()
            {
                const string aad = "00080001020304050607000000000000";
                const string plaintext1 = "08090a0b0c0d0e0f1011121314151617", plaintext2 = "18191a1b1c1d1e";
                const string ciphertext1 = "588c979a61c663d2f066d0c2c0f98980", ciphertext2 = "6d5f6b61dac384";
                const string mac = "17e8d12cfdf926e0";
                WriteHex(HCUBase + Key, "c0c1c2c3c4c5c6c7c8c9cacbcccdcecf");
                BeginCcm(0x08063012, aad);
                Equal(1, Read(Operation), "CCM input setup busy");
                RunFor();
                Expect(Read(Operation) == 0 && (Read(Status) & 0x103) == 0x101, "CCM authenticated input setup");
                Start(0x08043012, 16);
                Feed(plaintext1);
                RunFor();
                ExpectOutput(ciphertext1, "CCM encryption of the first block");
                Start(0x08053012, 7);
                Feed(plaintext2);
                RunFor();
                ExpectBlockPrefix(OutputFifo, 0, ciphertext2, "CCM encryption of the partial block");
                ExpectBlockPrefix(Tag, 4, mac, "CCM generated RFC 3610 tag");

                WriteHex(HCUBase + Tag, mac);
                BeginCcm(0x08063010, aad);
                RunFor();
                DecryptCcm(ciphertext1, ciphertext2);
                ExpectOutput(plaintext1, "CCM decryption of the first block");
                ExpectBlockPrefix(OutputFifo, 0, plaintext2, "CCM decryption of the partial block");
                Equal(3, Read(Status) & 3, "CCM authenticates the unmodified AAD");

                BeginCcm(0x08063010, "00080101020304050607000000000000");
                RunFor();
                DecryptCcm(ciphertext1, ciphertext2);
                Equal(1, Read(Status) & 3, "CCM rejects altered AAD");
            }

            public void CheckSM4()
            {
                const string plaintext = "0123456789abcdeffedcba9876543210", ciphertext = "681edf34d206965e86b3e94f536e4246";
                WriteHex(HCUBase + Key, plaintext);
                Start(0x22, 16);
                Feed(plaintext);
                RunFor();
                Expect(Read(Operation) == 0 && (Read(Status) & Done) != 0, "SM4-ECB encrypt completion");
                ExpectOutput(ciphertext, "SM4-ECB standard encryption vector");
                Start(0x20, 16);
                Feed(ciphertext);
                RunFor();
                ExpectOutput(plaintext, "SM4-ECB standard decryption vector");
            }

            public void CheckKeyLoad()
            {
                const int slotSize = 32;
                var image = new byte[32 * slotSize];
                Array.Fill(image, byte.MaxValue);
                Convert.FromHexString(AesKey).CopyTo(image, 0);
                for(var i = 0; i < slotSize; i++)
                {
                    image[image.Length - slotSize + i] = (byte)i;
                }
                var path = TemporaryFilesManager.Instance.GetTemporaryFile("hcu-nvr.bin");
                File.WriteAllBytes(path, image);
                efm.LoadHcuNvr(path);
                CheckKeyLoad(path);
            }

            public void CheckKeyLoad(string nvrPath)
            {
                bus.WriteDoubleWord(EfmBase, 0x00180309);
                bus.WriteDoubleWord(EfmBase + 8, 0x20);
                Expect(bus.ReadDoubleWord(EfmBase + 4) == 0x88 && efm.ErrorIRQ.IsSet, "locked EFM rejects slot transfer");
                LoadEfmKey(0);
                Expect(bus.ReadDoubleWord(EfmBase + 4) == 0 && !efm.ErrorIRQ.IsSet && !efm.IRQ.IsSet, "slot transfer busy");
                Equal(uint.MaxValue, bus.ReadDoubleWord(0x80000), "the other PFlash block is available during AES load");
                try
                {
                    bus.ReadDoubleWord(0);
                    throw new RecoverableException("AES load left its PFlash block accessible");
                }
                catch(BusAccessException)
                {
                    Expect(bus.ReadDoubleWord(EfmBase + 4) == 8 && efm.ErrorIRQ.IsSet, "AES block collision signals ACCERR");
                    bus.WriteDoubleWord(EfmBase + 4, 8);
                }
                try
                {
                    efm.LoadHcuNvr(nvrPath);
                    throw new RecoverableException("EFM allowed replacement of the HCU NVR during AES load");
                }
                catch(InvalidOperationException)
                {
                    Equal(0, bus.ReadDoubleWord(EfmBase + 4), "rejected image replacement leaves the command running");
                }
                bus.WriteDoubleWord(EfmBase, 0x1f180309);
                RunFor();
                Expect(bus.ReadDoubleWord(EfmBase + 4) == 0x81 && efm.IRQ.IsSet && Read(Key) == 0, "EFM latched slot zero; key stays unreadable");
                Equal(uint.MaxValue, bus.ReadDoubleWord(0), "the AES load releases its PFlash block");
                bus.WriteDoubleWord(EfmBase + 4, 1);
                Expect(!efm.IRQ.IsSet, "EFM completion IRQ clears");
                Start(0x12, 16);
                Feed(AesPlaintext);
                RunFor();
                ExpectOutput(AesCiphertext, "AES-128 with EFM slot zero");

                efm.LoadHcuNvr(nvrPath);
                LoadEfmKey(31);
                RunFor();
                Expect(bus.ReadDoubleWord(EfmBase + 4) == 0x81 && efm.IRQ.IsSet, "EFM slot 31 transfer complete");
                Start(0x212, 16);
                Feed("00112233445566778899aabbccddeeff");
                RunFor();
                ExpectOutput("8ea2b7ca516745bfeafc49904b496089", "AES-256 with EFM slot 31");
            }

            public void CheckMissingNVR()
            {
                WriteHex(HCUBase + Key, AesKey);
                LoadEfmKey(0);
                Equal(0, bus.ReadDoubleWord(EfmBase + 4), "EFM busy before detecting missing HCU NVR");
                RunFor();
                Expect(bus.ReadDoubleWord(EfmBase + 4) == 0xc1 && efm.IRQ.IsSet, "EFM reports missing HCU NVR");
                Start(0x12, 16);
                Feed(AesPlaintext);
                RunFor();
                ExpectOutput(AesCiphertext, "failed EFM transfer preserves the software key");
            }

            private void BeginCcm(uint control, string aad)
            {
                WriteHex(HCUBase + Counter, "0100000003020100a0a1a2a3a4a50000");
                Write(8, 23);
                Start(control, 0x00200020);
                Feed("5900000003020100a0a1a2a3a4a50017");
                Feed(aad);
            }

            private void DecryptCcm(string ciphertext1, string ciphertext2)
            {
                Start(0x08053010, 23);
                Feed(ciphertext1);
                Feed(ciphertext2);
                RunFor();
            }

            private void LoadEfmKey(uint slot)
            {
                bus.WriteDoubleWord(EfmBase, 0x00180309 | (slot << 24));
                bus.WriteDoubleWord(EfmBase + 4, 0x49);
                bus.WriteDoubleWord(EfmBase + 0x200, 0xfd9573f5);
                bus.WriteDoubleWord(EfmBase + 8, 0x20);
            }

            private void WriteDescriptor(int channel, uint source, uint sourceStep, uint destination, uint destinationStep, uint loops = 1)
            {
                var address = DmaBase + 0x400 + 0x20 * (ulong)channel;
                bus.WriteDoubleWord(address, source);
                bus.WriteDoubleWord(address + 4, 0x02020000 | sourceStep);
                bus.WriteDoubleWord(address + 8, 16);
                bus.WriteDoubleWord(address + 0x10, destination);
                bus.WriteDoubleWord(address + 0x14, (loops << 16) | destinationStep);
                bus.WriteDoubleWord(address + 0x1c, 8);
            }

            private void Start(uint control, uint length)
            {
                Write(Status, Done);
                Write(Control, control | 0xc0000000);
                Write(Length, length);
                Write(Operation, 1);
            }

            private void Feed(string hex)
            {
                foreach(var word in Words(hex.PadRight(32, '0')))
                {
                    Write(InputFifo, word);
                }
            }

            private void WriteHex(ulong address, string hex)
            {
                var words = Words(hex);
                for(var i = 0; i < words.Length; i++)
                {
                    bus.WriteDoubleWord(address + 4 * (ulong)i, words[i]);
                }
            }

            private void ExpectOutput(string expectedHex, string description)
            {
                var expected = Words(expectedHex);
                for(var i = 0; i < expected.Length; i++)
                {
                    Equal(expected[i], Read(OutputFifo), $"{description}, word {i}");
                }
            }

            private void ExpectBlockPrefix(ulong offset, ulong stride, string expectedHex, string description)
            {
                var actual = new byte[16];
                for(var i = 0; i < 4; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(actual.AsSpan(4 * i), Read(offset + stride * (ulong)i));
                }
                var expected = Convert.FromHexString(expectedHex);
                var prefix = actual.AsSpan(0, expected.Length);
                Expect(prefix.SequenceEqual(expected), $"{description}: expected {expectedHex}, got {Convert.ToHexString(prefix)}");
            }

            private static uint[] Words(string hex)
            {
                var bytes = Convert.FromHexString(hex);
                Expect(bytes.Length % 4 == 0, "test vector has a whole number of words");
                var words = new uint[bytes.Length / 4];
                for(var i = 0; i < words.Length; i++)
                {
                    words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4 * i));
                }
                return words;
            }

            private uint Read(ulong offset) => bus.ReadDoubleWord(HCUBase + offset);

            private void Write(ulong offset, uint value) => bus.WriteDoubleWord(HCUBase + offset, value);

            private static void RunFor(ulong microseconds = 10)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

            private static void Equal(uint expected, uint actual, string description)
                => Expect(expected == actual, $"{description}: expected 0x{expected:x}, got 0x{actual:x}");

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException($"HCU check failed: {description}");
                }
            }

            private const ulong HCUBase = 0x40067000, EfmBase = 0x40010000, DmaBase = 0x40008000, ClockGate = 0x4007d19c;
            private const ulong DmaClockGate = 0x4007d020;
            private const ulong Operation = 0, Control = 4, MessageInfo = 8, Length = 0x0c, Watermark = 0x14, IRQEnable = 0x18, Status = 0x1c;
            private const ulong Key = 0x20, Counter = 0x50, IV = 0x60, Tag = 0x70, InputFifo = 0xb0, OutputFifo = 0xb4;
            private const uint Done = 1, MacValid = 2, InputWatermark = 1 << 15;
            private const string AesKey = "2b7e151628aed2a6abf7158809cf4f3c";
            private const string AesPlaintext = "6bc1bee22e409f96e93d7e117393172a";
            private const string AesCiphertext = "3ad77bb40d7a3660a89ecaf32466ef97";
            private readonly IBusController bus;
            private readonly YuntuHCU hcu;
            private readonly YuntuEFM efm;
        }
    }
}
