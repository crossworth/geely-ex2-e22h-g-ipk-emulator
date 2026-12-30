using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.I2C;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuI2CTests
    {
        public static void CheckYuntuI2CGuestRxWatermarkDMA(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestRxWatermarkDMA(machine);
            Console.WriteLine("I2C0 RX DMA starts at the guest RXFIFO.WATER write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestRxDMAEnable(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestRxDMAEnable(machine);
            Console.WriteLine("I2C0 RX DMA starts at the guest MCTRL.RXDMAEN write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestTargetRxDMAEnable(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestTargetRxDMAEnable(machine);
            Console.WriteLine("I2C1 target RX DMA starts at the guest SCTRL.RXDMAEN write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestReceivePopTxDMA(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestReceivePopTxDMA(machine);
            Console.WriteLine("I2C0 RX FIFO pop schedules the TX DMA deadline");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestEnableWithLowSCL(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestSclLowTimeoutSetup(machine, (YuntuGPIO)machine["sysbus.gpioa"]);
            Console.WriteLine("I2C0 starts the SCL-low timeout at the guest MEN write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestTimeoutWithLowSCL(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestSclLowTimeoutSetup(machine, (YuntuGPIO)machine["sysbus.gpioa"], programTimeout: true);
            Console.WriteLine("I2C0 starts the SCL-low timeout at the guest TOCFG write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestMasterStatusAcknowledge(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestMasterStatusAcknowledge(machine);
            Console.WriteLine("I2C0 STOPIF and MATIF acknowledgements release IRQ24 at the guest stores");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestTargetRepeatStartAcknowledge(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestTargetRepeatStartAcknowledge(machine, (YuntuGPIO)machine["sysbus.gpioa"]);
            Console.WriteLine("I2C0 acknowledges the target repeated START at the guest SSTS write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CGuestTargetAddressStallTimeout(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckGuestTargetAddressStallTimeout(machine);
            Console.WriteLine("I2C1 guest ADRSTALL schedules the I2C0 line-low timeout");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CTargetTransmitStallBeforeStop(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckTargetTransmitStallBeforeStop();
            Console.WriteLine("I2C0 waits for a transmit-stalled target before STOP");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CCommandStopWithHeldSDA(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckCommandStopWithHeldSDA((YuntuGPIO)machine["sysbus.gpioa"]);
            Console.WriteLine("I2C0 reports arbitration loss when SDA prevents a command-mode STOP");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CPeerResetDuringRead(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckPeerResetDuringRead();
            Console.WriteLine("I2C0 keeps the bits sampled before a target reset");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CPeerResetDuringManualAcknowledgement(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckPeerResetDuringManualAcknowledgement();
            Console.WriteLine("I2C0 samples the held bus after a target reset during manual ACK");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CTargetManualAckArbitration(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckTargetManualAckArbitration();
            Console.WriteLine("I2C1 resumes on repeated START after losing manual ACK arbitration");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CControllerEEPROMRead(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckWiredControllers(machine, (YuntuGPIO)machine["sysbus.gpioa"], eepromRead: true);
            Console.WriteLine("I2C2 retries a NACKed address and reads through a wired repeated START");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CCoincidentFilteredRiseAfterGate(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckCoincidentFilteredRiseAfterGate((YuntuGPIO)machine["sysbus.gpioa"]);
            Console.WriteLine("I2C0 qualifies coincident SDA and SCL rises without an external STOP");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CFilterRearmedAtExpiry(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var test = new MasterFixture(machine);
            test.CheckFilterRearmedAtExpiry((YuntuGPIO)machine["sysbus.gpioa"]);
            test.CheckLineLowTimeoutReplacementAtExpiry();
            Console.WriteLine("I2C0 qualifies a rearmed SDA filter only after functional clocks resume");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CTargetPowerDown(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckTargetPowerDown(machine);
            Console.WriteLine("I2C2 pin target stops accepting new addresses in PowerDown");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CTargetFilterWriteProtection(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckTargetFilterWriteProtection((YuntuGPIO)machine["sysbus.gpioa"]);
            Console.WriteLine("I2C0 retains FILTEN while the target remains enabled");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2CTargetLiveReceiveStall(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MasterFixture(machine).CheckExternalTargetTransfer((YuntuGPIO)machine["sysbus.gpioa"], liveReceiveStallOnly: true);
            Console.WriteLine("I2C0 applies a live RXSTALL write between received bytes");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuI2C(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var test = new MasterFixture(machine);
            test.CheckClockAndWrite();
            test.CheckCombinedRead();
            test.CheckNackAndReset();
            test.CheckEnabledTiming();
            test.CheckAutomaticStopOrder();
            test.CheckTenBitAddressing();
            test.CheckBusIdleInterval();
            test.CheckReceiveClocking();
            test.CheckReceiveSurvivesFifoReset();
            test.CheckMasterTransmitAbort();
            test.CheckByteDMA();
            test.CheckMasterDMAWatermarks();
            test.CheckTargetTransfers();
            test.CheckTargetReadAcknowledgements();
            test.CheckTargetManualAcknowledgement();
            test.CheckTargetManualAckArbitration();
            test.CheckTargetRejectsReadAddress();
            test.CheckTargetDMA();
            test.CheckSimultaneousTargetDMA();
            test.CheckTargetAddressModes();
            test.CheckTenBitTargetTransfers();
            test.CheckTargetGeneralCall();
            test.CheckTargetConditionInterrupts();
            test.CheckTargetEnableAfterStart();
            test.CheckTargetLowTimeout();
            test.CheckTargetTransmitStallBeforeStop();
            test.CheckPeerResetDuringRead();
            test.CheckPeerResetDuringManualAcknowledgement();
            test.CheckStartBusBusy();
            test.CheckTargetRepeatedStartDirection();
            test.CheckReceiveMatchRearm();
            test.CheckMaskedReceiveMatch();
            test.CheckRemoteBusIdleInterval();
            test.CheckHighSpeedTransmit();
            test.CheckHighSpeedTarget();
            test.CheckReceiveMatchWithFullFifo();
            test.CheckDiscardSkipsMatch();
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            test.CheckExternalBusLineTimeout(portA);
            test.CheckMasterTimeoutSurvivesDisable(portA);
            test.CheckExternalClockStretch(portA);
            test.CheckCommandStopWithHeldSDA(portA);
            test.CheckUltraFastTransmit(portA);
            test.CheckExternalLineFilter(portA);
            test.CheckCoincidentFilteredRiseAfterGate(portA);
            test.CheckFilterRearmedAtExpiry(portA);
            test.CheckLineLowTimeoutReplacementAtExpiry();
            test.CheckExternalPadRoutes(machine);
            test.CheckMasterPinTransfer(portA);
            test.CheckMasterPinClockSynchronization(portA);
            test.CheckWiredControllers(machine, portA);
            test.CheckWiredControllers(machine, portA, eepromRead: true);
            test.CheckHighSpeedPinTransfer(portA);
            test.CheckUltraFastPinTransfer(portA);
            test.CheckPushPullPinRead(portA);
            test.CheckMasterClockDivision(portA);
            test.CheckMasterArbitration(portA);
            test.CheckReadAcknowledgementArbitration(portA);
            test.CheckExternalStartAndStop(portA);
            test.CheckMasterBusRecoveryAfterReset(portA);
            test.CheckExternalTargetTransfer(portA);
            test.CheckTargetReleaseAfterReset(portA);
            test.CheckTargetFilterWriteProtection(portA);
            test.CheckExternalTargetTiming(portA);
            test.CheckFractionalPLLMasterPins(portA);
            test.CheckGuestBusClockAccess(machine);
            test.CheckGuestReceiveResume(machine);
            test.CheckGuestStartCommand(machine, portA);
            test.CheckGuestNackRecovery(machine, portA);
            test.CheckGuestOperationErrorRecovery(machine);
            test.CheckGuestSclLowTimeoutSetup(machine, portA);
            test.CheckGuestSclLowTimeoutSetup(machine, portA, programTimeout: true);
            test.CheckGuestMasterInterruptEnable(machine);
            test.CheckGuestMasterStatusAcknowledge(machine);
            test.CheckGuestTargetRepeatStartAcknowledge(machine, portA);
            test.CheckGuestTargetAddressStallTimeout(machine);
            test.CheckGuestTargetAddressResume(machine, portA);
            test.CheckGuestTargetTransmitResume(machine, portA);
            test.CheckGuestTargetReceiveStop(machine);
            test.CheckGuestTargetControlReceiveStop(machine);
            test.CheckGuestTargetManualAcknowledgement(machine);
            test.CheckGuestTargetStoreMultiple(machine);
            test.CheckGuestRxDMAEnable(machine);
            test.CheckGuestTargetRxDMAEnable(machine);
            test.CheckGuestReceivePopTxDMA(machine);
            test.CheckGuestRxWatermarkDMA(machine);
            test.CheckTargetPowerDown(machine);
            test.CheckMasterPadRecoveryAfterMachineReset(machine, portA);
            Console.WriteLine("IPK I2C checks passed");
            Environment.ExitCode = 0;
        }

        private sealed class MasterFixture
        {
            public MasterFixture(IMachine machine)
            {
                bus = machine.SystemBus;
                controller = (YuntuI2C)machine["sysbus.i2c0"];
                target = (YuntuI2CTestTarget)machine["sysbus.i2c0.target"];
                lowTenBitTarget = (YuntuI2CTestTarget)machine["sysbus.i2c0.lowTenBitTarget"];
                highTenBitTarget = (YuntuI2CTestTarget)machine["sysbus.i2c0.highTenBitTarget"];
                peer = (YuntuI2C)machine["sysbus.i2c1"];
            }

            public void CheckClockAndWrite()
            {
                CheckResetValues();
                bus.WriteDoubleWord(Control, 1);
                Equal(bus.ReadDoubleWord(Control), 0, "IPC clock blocks register writes");
                Configure();

                // The vendor demo writes to a 7-bit EEPROM at 100 kHz and sends STOP.
                bus.WriteDoubleWord(Interrupts, StopFlag);
                Command(0x1a0);
                Command(2);
                Command(0xaa);
                Command(0xbb);
                Equal(TxCount, 4, "four queued master commands");
                RunFor(49);
                bus.WriteDoubleWord(ClockControl, I2CClock & ~1u);
                RunFor(300);
                Equal(TxCount, 4, "gated IPC clock stops the master sequencer");
                bus.WriteDoubleWord(ClockControl, I2CClock);
                RunFor(40);
                Equal(TxCount, 4, "address still takes nine SCL periods after ungating");
                RunFor(2);
                Equal(TxCount, 3, "queued address completes at 100 kHz");
                Command(0x200);
                RunFor(299);
                Equal(bus.ReadDoubleWord(Status), TxReady | StopFlag, "STOP completes write and releases bus");
                Expect(controller.MasterIRQ.IsSet, "STOP raises master IRQ");
                Equal(target.Transmissions, 1, "target receives one STOP");
                bus.WriteDoubleWord(Status, StopFlag);
                Expect(!controller.MasterIRQ.IsSet, "STOP W1C clears IRQ");
            }

            public void CheckCombinedRead()
            {
                // The vendor demo writes the EEPROM pointer without STOP, then reads seven bytes.
                const uint timeoutFlag = 1 << 8;
                bus.WriteDoubleWord(Timeout, 3); // 3 * 256 divided clock cycles at 12 MHz.
                bus.WriteDoubleWord(Interrupts, RxReady | OperationError | timeoutFlag);
                bus.WriteDoubleWord(RxFifo, 1);
                Command(0x1a0);
                Command(2);
                RunFor(180);
                Equal(bus.ReadDoubleWord(Status), TxReady | BusBusy | OperationError, "empty TX FIFO holds BUSY and latches OPERRIF");
                Expect(controller.MasterIRQ.IsSet, "OPERRIE raises IRQ while the command FIFO is empty");
                Equal(target.Transmissions, 1, "no STOP during combined transfer");
                Command(0x1a1);
                Command(0x406);
                Command(0x200);
                bus.WriteDoubleWord(Interrupts, RxReady | timeoutFlag);
                RunForNanoseconds(63999);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "TX underflow timeout waits the full 64 us");
                Expect(!controller.MasterIRQ.IsSet, "TOIE stays idle before the underflow timeout");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status), BusBusy | OperationError | timeoutFlag, "TX underflow sets TOIF after 64 us of SCL low");
                Expect(controller.MasterIRQ.IsSet, "TOIE raises IRQ on the TX underflow timeout");
                Equal(TxCount, 3, "queued repeated START waits for OPERRIF acknowledgement");
                bus.WriteDoubleWord(Status, OperationError);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "SCL release clears TOIF");
                Expect(!controller.MasterIRQ.IsSet, "OPERRIF W1C releases IRQ and permits the next command");
                bus.WriteDoubleWord(Timeout, 0);
                RunFor(811);
                Equal(RxCount, 4, "receive pauses on full FIFO");
                Equal(TxCount, 1, "STOP stays pending while receive FIFO is full");
                Expect(controller.MasterIRQ.IsSet, "RX watermark raises master IRQ");
                Equal(bus.ReadDoubleWord(Data), 0xaa, "combined read returns first written byte");
                Equal(bus.ReadDoubleWord(Data), 0xbb, "combined read returns second written byte");
                Equal(bus.ReadDoubleWord(Data), 4, "combined read continues from selected pointer");
                Expect(!controller.MasterIRQ.IsSet, "draining to watermark lowers IRQ");
                Equal(bus.ReadDoubleWord(Data), 5, "final byte in first FIFO fill");
                RunFor(281);
                Equal(RxCount, 3, "remaining bytes arrive after space becomes available");
                Equal(bus.ReadDoubleWord(Data), 6, "fifth received byte");
                Equal(bus.ReadDoubleWord(Data), 7, "sixth received byte");
                Equal(bus.ReadDoubleWord(Data), 8, "seventh received byte");
                Equal(bus.ReadDoubleWord(Data), 0x10000, "EMPTY on reads after draining RX FIFO");
                Equal(bus.ReadDoubleWord(Status), TxReady | StopFlag, "combined read sends STOP");
                Equal(target.Transmissions, 2, "only one STOP for combined transfer");
                bus.WriteDoubleWord(Status, StopFlag);
            }

            public void CheckNackAndReset()
            {
                bus.WriteDoubleWord(Interrupts, Nack | StopFlag);
                Command(0x1a2);
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), BusBusy | Nack,
                    "NACK sets its flag while automatic STOP is still on the wire");
                Expect(controller.MasterIRQ.IsSet, "NACK raises master IRQ before STOP");
                RunForNanoseconds(9999);
                Equal(bus.ReadDoubleWord(Status) & StopFlag, 0, "automatic STOP waits its own SCL period");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status), TxReady | Nack | StopFlag, "unattached address terminates with NACK and STOP");
                Expect(controller.MasterIRQ.IsSet, "NACK raises master IRQ");
                bus.WriteDoubleWord(Status, Nack);
                Expect(controller.MasterIRQ.IsSet, "clearing NACK preserves pending STOP");
                Equal(bus.ReadDoubleWord(Status), TxReady | StopFlag, "NACK W1C preserves other status");
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                CheckResetValues();
                Expect(!controller.MasterIRQ.IsSet, "IPC reset clears master IRQ");
            }

            public void CheckByteDMA()
            {
                Configure();
                bus.WriteDoubleWord(DmaClockControl, 1);
                bus.WriteDoubleWord(DmaBase + 0x40, 44);
                bus.WriteDoubleWord(DmaBase + 0x400, Data);
                bus.WriteDoubleWord(DmaBase + 0x404, 0);
                bus.WriteDoubleWord(DmaBase + 0x408, 1);
                bus.WriteDoubleWord(DmaBase + 0x410, Destination);
                bus.WriteDoubleWord(DmaBase + 0x414, (2u << 16) | 1);
                bus.WriteDoubleWord(DmaBase + 0x41c, (2u << 16) | 0x8008);
                bus.WriteDoubleWord(DmaBase + 0x18, 1);
                bus.WriteDoubleWord(Control, 0x10000001);
                Command(0x1a0);
                Command(2);
                Command(0x1a1);
                Command(0x401);
                RunFor(180);
                Command(0x200);
                RunFor(281);
                Equal(bus.ReadByte(Destination), 0xaa, "first RX DMA byte from MDATA");
                Equal(bus.ReadByte(Destination + 1), 0xbb, "second RX DMA byte from MDATA");
                Equal(RxCount, 0, "RX DMA drains receive FIFO");
                Equal(bus.ReadDoubleWord(DmaBase + 4) & 1, 1, "RX DMA marks channel complete");
            }

            public void CheckMasterDMAWatermarks()
            {
                const uint dmaRequestEnable = DmaBase + 0x18, dmaRequestStatus = DmaBase + 0x1c;
                const uint dmaMux = DmaBase + 0x40;
                const byte txSelector = 45, rxSelector = 44;
                const uint txRequest = 1u << 0, rxRequest = 1u << 1;
                const uint txDma = 1u << 29, rxDma = 1u << 28, masterWithDMA = 1 | txDma | rxDma;
                uint Requests() => bus.ReadDoubleWord(dmaRequestStatus) & (txRequest | rxRequest);

                bus.WriteDoubleWord(DmaClockControl, 1);
                var previousDMAEnable = bus.ReadDoubleWord(dmaRequestEnable);
                var previousDMAMux = bus.ReadDoubleWord(dmaMux);
                bus.WriteDoubleWord(dmaRequestEnable, 0); // Observe HRS without draining or filling either FIFO.
                bus.WriteByte(dmaMux, txSelector);
                bus.WriteByte(dmaMux + 1, rxSelector);
                Equal(bus.ReadDoubleWord(dmaMux) & 0xffff, (uint)((rxSelector << 8) | txSelector), "DMA channels 0 and 1 select I2C0 TX and RX");
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(TxFifo, 0);
                bus.WriteDoubleWord(RxFifo, 4);
                Equal(Requests(), 0, "Cleared MCTRL DMA enables suppress requests with either FIFO ready");
                bus.WriteDoubleWord(Control, masterWithDMA);
                Equal(Requests(), txRequest, "The empty TX FIFO requests DMA even at WATER=0");

                bus.WriteDoubleWord(TxFifo, 1);
                Command(0x1a1);
                Equal(TxCount, 1, "One queued START reaches the configured TX watermark");
                Equal(bus.ReadDoubleWord(Status) & TxReady, TxReady, "TXIF includes equality with the TX watermark");
                Equal(Requests(), 0, "TX DMA stays low at nonempty COUNT=WATER=1");
                bus.WriteDoubleWord(TxFifo, 2);
                Equal(Requests(), txRequest, "TX DMA asserts when nonempty COUNT is below WATER");
                bus.WriteDoubleWord(TxFifo, 1);
                Command(0x403);
                Command(0x200);

                RunFor(360);
                Equal(RxCount, 3, "Three bytes are stored before the final receive clock");
                Equal(Requests(), 0, "RX DMA stays low below the watermark with space in the FIFO");
                RunFor(90);
                Equal(RxCount, 4, "The fourth byte fills the RX FIFO at its watermark");
                Equal(bus.ReadDoubleWord(Status) & RxReady, 0, "RXIF requires COUNT strictly greater than WATER");
                Equal(Requests(), rxRequest, "RX DMA asserts at full COUNT=WATER=4 while RXIF stays clear");

                bus.WriteDoubleWord(Control, 1 | txDma);
                Equal(Requests(), 0, "Clearing RXDMAEN retracts the full-FIFO request");
                bus.WriteDoubleWord(Control, masterWithDMA);
                Equal(Requests(), rxRequest, "Enabling RXDMAEN restores the full-FIFO request");
                bus.WriteDoubleWord(ClockControl, I2CClock & ~1u);
                Equal(Requests(), 0, "Closing the functional clock gate retracts master DMA requests");
                bus.WriteDoubleWord(ClockControl, I2CClock);
                Equal(Requests(), rxRequest, "Reopening the gate restores the outstanding RX request");
                bus.ReadByte(Data);
                Equal(Requests(), 0, "Reading one byte retracts the RX request below the watermark");

                RunFor(10);
                Equal(Requests(), txRequest, "The completed STOP leaves an empty FIFO requesting TX DMA");
                bus.WriteDoubleWord(Control, txDma | rxDma);
                Equal(Requests(), 0, "MEN=0 retracts the TX request with TXDMAEN still set");

                bus.WriteDoubleWord(ClockControl, I2CClock | 2); // Discard the unread RX bytes before the next fixture.
                bus.WriteDoubleWord(ClockControl, I2CClock);
                bus.WriteDoubleWord(dmaMux, previousDMAMux);
                bus.WriteDoubleWord(dmaRequestEnable, previousDMAEnable);
            }

            public void CheckEnabledTiming()
            {
                bus.WriteDoubleWord(ClockControl, I2CClock);
                bus.WriteDoubleWord(Timing, 0x0b090000);
                bus.WriteDoubleWord(Control, 1);

                Command(0x1a0);
                Command(2);
                RunForNanoseconds(1000);
                bus.WriteDoubleWord(Timing, 0);
                bus.WriteDoubleWord(Filter, 7);
                Equal(bus.ReadDoubleWord(Timing), 0x0b090000, "MEN blocks changes to MCLKCFG");
                Equal(bus.ReadDoubleWord(Filter), 0, "MEN blocks changes to MFLTCFG");

                // 9 periods of 24 undivided clocks at 48 MHz, including 2 clocks of overhead per period.
                RunForNanoseconds(3499);
                Equal(TxCount, 2, "address remains queued one nanosecond before completion");
                RunForNanoseconds(1);
                Equal(TxCount, 1, "address completes at the configured SCL rate");
                RunForNanoseconds(4499);
                Equal(TxCount, 1, "next byte still uses the protected timings");
                RunForNanoseconds(1);
                Equal(TxCount, 0, "next byte completes after the same number of SCL periods");
                bus.WriteDoubleWord(Status, OperationError);
                Equal(bus.ReadDoubleWord(Status) & OperationError, 0, "an empty FIFO does not relatch an acknowledged underflow");

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Timing, 0x0c0a0000);
                bus.WriteDoubleWord(Filter, 2);
                Equal(bus.ReadDoubleWord(Timing), 0x0c0a0000, "clearing MEN permits writes to MCLKCFG");
                Equal(bus.ReadDoubleWord(Filter), 2, "clearing MEN permits writes to MFLTCFG");

                // With DIV=2, FLTSCL=1 adds no divided cycle, while FLTSCL=5 adds one.
                // FLTSDA is maximal in both cases and has no role in the SCL period.
                bus.WriteDoubleWord(Timing, 0x0b090000);
                foreach(var (sclFilter, duration) in new (uint Filter, ulong Duration)[] { (1, 16500), (5, 17250) })
                {
                    bus.WriteDoubleWord(Filter, (sclFilter << 24) | (0xfu << 16) | 2);
                    bus.WriteDoubleWord(Control, 1);
                    Command(0x1a0);
                    RunForNanoseconds(duration - 1);
                    Equal(TxCount, 1, "address remains queued before the filtered SCL deadline");
                    RunForNanoseconds(1);
                    Equal(TxCount, 0, "address completes at the filtered SCL deadline");
                    bus.WriteDoubleWord(Control, 0);
                    bus.WriteDoubleWord(Status, OperationError);
                }
            }

            public void CheckAutomaticStopOrder()
            {
                var previousStops = target.Transmissions;
                bus.WriteDoubleWord(Timing, 0x0b090000);
                bus.WriteDoubleWord(Filter, 0);
                bus.WriteDoubleWord(Interrupts, StopFlag);
                bus.WriteDoubleWord(Control, 1 | (1u << 14));

                Command(0x1a0);
                RunForNanoseconds(4700);
                Equal(TxCount, 0, "automatic STOP starts after the address drains the command FIFO");
                Equal(bus.ReadDoubleWord(Status) & OperationError, 0, "ASTOP prevents an empty-command error");
                Command(0x1a0);
                RunForNanoseconds(299);
                Expect(!controller.MasterIRQ.IsSet, "STOP is still on the wire");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "automatic STOP completes despite a queued START");
                Equal(target.Transmissions, previousStops + 1, "target sees the first STOP");
                Equal(TxCount, 1, "queued START remains in the FIFO after STOP");

                bus.WriteDoubleWord(Status, StopFlag);
                RunForNanoseconds(4499);
                Equal(TxCount, 1, "queued START takes nine SCL periods after STOP");
                RunForNanoseconds(1);
                Equal(TxCount, 0, "second START completes in its own wire interval");
                RunForNanoseconds(500);
                Equal(target.Transmissions, previousStops + 2, "target sees the second automatic STOP");
                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(Interrupts, 0);
                bus.WriteDoubleWord(Control, 0);
            }

            public void CheckTenBitAddressing()
            {
                Configure();
                const uint failure = Nack | StopFlag;

                void ClearAddressFailure()
                {
                    bus.WriteDoubleWord(TxFifo, 1u << 15);
                    bus.WriteDoubleWord(Status, failure);
                }

                Command(0x1f2);
                Command(0x50);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & failure, failure, "unmatched high address prefix receives NACK");
                Equal(TxCount, 1, "low address byte remains queued after a prefix NACK");
                ClearAddressFailure();

                Command(0x1f4);
                Command(0x54);
                RunFor(91);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | failure), BusBusy, "matching high prefix receives ACK");
                Equal(TxCount, 1, "low address byte has its own ACK slot");
                RunFor(110);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | failure), failure, "unmatched low address byte receives NACK");
                Equal(highTenBitTarget.Transmissions, 0, "partial address match does not select the endpoint");
                ClearAddressFailure();

                Command(0x1f1);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & failure, failure, "ten-bit read header needs a previously selected address");
                ClearAddressFailure();

                Command(0x1f4);
                Command(0x53);
                Command(0x200);
                RunFor(200);
                Equal(highTenBitTarget.Transmissions, 1, "native attachment at 0x253 selects the ten-bit endpoint");
                bus.WriteDoubleWord(Status, StopFlag);

                var sevenBitStops = target.Transmissions;
                Command(0x1f0);
                Command(0x50);
                Command(4);
                Command(0x1f1);
                RunFor(362);
                Equal(bus.ReadDoubleWord(Status), TxReady | BusBusy | OperationError, "ten-bit repeated START retains the selected target after underflow");
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x401);
                Command(0x200);
                RunFor(200);
                Equal(bus.ReadDoubleWord(Data), 4, "ten-bit read returns data from the selected pointer");
                Equal(bus.ReadDoubleWord(Data), 5, "ten-bit read returns the next byte");
                Equal(lowTenBitTarget.Transmissions, 1, "ten-bit target sees a single combined transaction");
                Equal(target.Transmissions, sevenBitStops, "seven-bit endpoint at 0x50 stays idle");
                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(Control, 0);
            }

            public void CheckBusIdleInterval()
            {
                bus.WriteDoubleWord(Timing, 0x0d090000);
                bus.WriteDoubleWord(Filter, 2);
                bus.WriteDoubleWord(Timeout, 12u << 16); // 12 divided clocks at 48 MHz / 4 = 1 µs.
                bus.WriteDoubleWord(Control, 1);
                const uint active = 1u << 17;

                Equal(bus.ReadDoubleWord(Status) & (active | BusBusy), BusBusy, "MEN begins qualifying an already high bus");
                Command(0x1a0);
                Command(0x1a0);
                Command(0x200);
                Command(0x1a0);
                RunForNanoseconds(250);
                bus.WriteDoubleWord(ClockControl, I2CClock & ~1u);
                RunFor(20);
                bus.WriteDoubleWord(ClockControl, I2CClock);
                RunForNanoseconds(749);
                Equal(bus.ReadDoubleWord(Status) & (active | BusBusy), BusBusy, "initial qualification needs a full interval of functional clocks");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & (active | BusBusy), active | BusBusy, "queued START begins when the initial interval expires");
                RunForNanoseconds(35999);
                Equal(TxCount, 3, "second address remains queued before repeated START completes");
                RunForNanoseconds(1);
                Equal(TxCount, 2, "repeated START inside a transfer has no bus-idle delay");
                RunForNanoseconds(2000);
                Equal(TxCount, 1, "STOP completes and leaves the fresh START queued");
                Equal(bus.ReadDoubleWord(Status) & (active | BusBusy | StopFlag), StopFlag, "qualification starts after STOP on the idle bus");
                RunForNanoseconds(250);
                bus.WriteDoubleWord(ClockControl, I2CClock & ~1u);
                RunFor(20);
                bus.WriteDoubleWord(ClockControl, I2CClock);
                RunForNanoseconds(749);
                Equal(bus.ReadDoubleWord(Status) & active, 0, "gated idle qualification pauses with one nanosecond left");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & active, active, "fresh START begins when idle is qualified");
                RunForNanoseconds(17999);
                Equal(TxCount, 1, "fresh address still on the wire before its ACK slot ends");
                RunForNanoseconds(1);
                Equal(TxCount, 0, "fresh address completes after nine SCL periods");
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x200);
                RunForNanoseconds(3000);
                bus.WriteDoubleWord(Status, StopFlag);

                Command(0x1a2); // No target at 0x51.
                Command(0x1a0);
                RunForNanoseconds(21000);
                Equal(TxCount, 1, "NACK halts the queued START even after the bus becomes idle");
                bus.WriteDoubleWord(Status, Nack | StopFlag);
                Equal(bus.ReadDoubleWord(Status) & active, active, "clearing NACK can immediately start on a qualified bus");
                RunForNanoseconds(18000);
                Equal(TxCount, 0, "command resumes without repeating the elapsed qualification");
                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, OperationError);
                bus.WriteDoubleWord(Timeout, 0);
            }

            public void CheckReceiveClocking()
            {
                const uint timeoutFlag = 1u << 8;
                Configure();
                bus.WriteDoubleWord(Timeout, 3); // 64 µs at the divided 12 MHz clock.
                bus.WriteDoubleWord(Interrupts, timeoutFlag);
                var firstRead = target.ReadRequests;
                Command(0x1a0);
                Command(0x20);
                Command(0x1a1);
                Command(0x403);
                RunFor(270);
                Equal(bus.ReadDoubleWord(Status) & OperationError, 0, "empty command FIFO does not interrupt a pending receive");
                Command(0x400);
                RunForNanoseconds(89999);
                Equal(target.ReadRequests, firstRead, "target response is untouched before the first receive byte completes");
                RunForNanoseconds(1);
                Equal(target.ReadRequests, firstRead + 1, "first clocked byte requests the bulk response");
                RunFor(270);
                Equal(RxCount, 4, "first receive fills the FIFO");
                Equal(target.ReadRequests, firstRead + 1, "queued receive leaves the target untouched while the FIFO is full");
                RunForNanoseconds(63999);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "master's own RX hold takes the full programmed low interval");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, timeoutFlag, "master RX FIFO hold sets TOIF at 64 µs");
                Expect(controller.MasterIRQ.IsSet, "internal SCL hold raises the enabled timeout IRQ");
                Equal(bus.ReadDoubleWord(Data), 0x20, "first read drains a byte and allows another clocked receive");
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "draining the master RX FIFO clears TOIF");
                Expect(!controller.MasterIRQ.IsSet, "draining the master RX FIFO releases the timeout IRQ");
                RunForNanoseconds(89999);
                Equal(target.ReadRequests, firstRead + 1, "draining the FIFO still leaves a full byte to clock");
                RunForNanoseconds(1);
                Equal(target.ReadRequests, firstRead + 2, "room in the FIFO lets the second receive reach the target");
                for(var expected = 0x21u; expected <= 0x24; expected++)
                {
                    Equal(bus.ReadDoubleWord(Data), expected, "back-to-back receive commands preserve data order");
                }

                bus.WriteDoubleWord(Status, OperationError);
                Command(0x403);
                RunForNanoseconds(89999);
                bus.WriteDoubleWord(Control, 0);
                Equal(target.ReadRequests, firstRead + 2, "disabling MEN before the first clocked byte preserves device data");
                bus.WriteDoubleWord(Control, 1);
                Command(0x1a1);
                Command(0x403);
                Command(0x601);
                Command(0x200);
                RunFor(450);
                Equal(RxCount, 4, "receive fills FIFO after re-enabling MEN");
                Equal(target.ReadRequests, firstRead + 3, "discard command waits for its first byte");
                RunFor(190);
                Equal(target.ReadRequests, firstRead + 4, "receive-discard clocks bytes while the RX FIFO is full");
                Equal(RxCount, 4, "discard keeps the original four bytes queued");
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "full FIFO does not time out during a discard command");
                for(var expected = 0x25u; expected <= 0x28; expected++)
                {
                    Equal(bus.ReadDoubleWord(Data), expected, "abort and discard preserve received data order");
                }
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "discard allows the queued STOP");
                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Timeout, 0);
                bus.WriteDoubleWord(Interrupts, 0);
            }

            public void CheckReceiveSurvivesFifoReset()
            {
                const uint fifoReset = 1u << 15, stop = 0x200, masterActive = 1u << 17;
                const byte firstAddress = 0x70;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                Command(0x1a0);
                Command(firstAddress);
                Command(0x1a1);
                Command(0x402); // Receive three bytes.
                RunFor(270);
                Command(stop);
                RunFor(135); // One byte has reached RXFIFO and the next is on the wire.
                Equal(RxCount, 1, "The first received byte is queued before the FIFO resets");
                Equal(TxCount, 1, "The STOP is still queued while the receive command is active");

                bus.WriteDoubleWord(TxFifo, fifoReset);
                bus.WriteDoubleWord(RxFifo, fifoReset);
                Equal(TxCount, 0, "TXFIFO reset removes the queued STOP");
                Equal(RxCount, 0, "RXFIFO reset clears the queued byte");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive), BusBusy | masterActive,
                    "The receive command stays active after resetting both FIFOs");
                Command(stop);

                RunForNanoseconds(44999);
                Equal(RxCount, 0, "The in-flight byte has one nanosecond left on its original deadline");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Data), target.Peek(firstAddress + 1), "The second byte arrives after FIFO reset");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), target.Peek(firstAddress + 2), "The receive command delivers its remaining byte before STOP");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | OperationError | Nack | StopFlag), StopFlag,
                    "The new STOP completes after the surviving receive command");
                bus.WriteDoubleWord(Status, StopFlag);
            }

            public void CheckMasterTransmitAbort()
            {
                const uint fifoReset = 1u << 15, stop = 0x200, masterActive = 1u << 17;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                Command(0x1a0);
                Command(0x70);
                Command(0x4b);
                RunFor(135);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive | StopFlag), BusBusy | masterActive,
                    "The master is transmitting when software aborts the transfer");

                // The ME05 SDK abort sequence masks events, resets both FIFOs, and queues STOP.
                bus.WriteDoubleWord(Interrupts, 0);
                bus.WriteDoubleWord(TxFifo, fifoReset);
                bus.WriteDoubleWord(RxFifo, fifoReset);
                Command(stop);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag,
                    "A STOP queued after both FIFO resets terminates the aborted transmit transfer");
                bus.WriteDoubleWord(Status, uint.MaxValue);
            }

            public void CheckTargetTransfers()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveData = peerBase + 0x114;
                const uint slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, repeatedStart = 1u << 5, active = 1u << 17;
                const uint matchA = 1u << 9, stalls = 0xd0, addressInData = 1u << 20;

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(TxFifo, 1u << 15);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock);
                Equal(bus.ReadDoubleWord(slaveStatus), 0, "target status resets idle");
                Equal(bus.ReadDoubleWord(slaveData), 1u << 16, "target RX buffer resets empty");
                bus.WriteDoubleWord(slaveAddresses, 0x54); // Seven-bit address 0x2a shifted left.
                bus.WriteDoubleWord(slaveInterrupts, addressValid | repeatedStart | StopFlag | RxReady | TxReady);
                bus.WriteDoubleWord(slaveControl, 1 | stalls);
                Command(0x154);
                Command(0x37);
                Command(0x56);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus), addressValid | matchA | BusBusy | active, "target address match is visible after ACK");
                Expect(peer.SlaveIRQ.IsSet, "address valid raises slave IRQ");
                RunFor(180);
                Equal(TxCount, 2, "ADRSTALL holds master before data");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR returns the write address and valid bit");
                Expect(!peer.SlaveIRQ.IsSet, "SRADDR read clears address IRQ and releases ADRSTALL");
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & RxReady, RxReady, "first byte sets the target RX flag");
                RunFor(100);
                Equal(TxCount, 1, "RXSTALL holds master while the target RX buffer is full");
                Equal(bus.ReadByte(slaveData), 0x37, "byte access to SDATA drains the first received byte");
                Expect(!peer.SlaveIRQ.IsSet, "draining target RX deasserts interrupt");
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveData), 0x56, "next byte reaches the target after release");

                bus.WriteDoubleWord(slaveControl, 1 | stalls | addressInData);
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x155);
                Command(0x401);
                Command(0x200);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | repeatedStart | TxReady),
                    addressValid | repeatedStart | TxReady, "repeated read START raises RSIF, ADDRIF and TXIF");
                Equal(bus.ReadDoubleWord(slaveData), 0x55, "RXCFG exposes and clears address via SDATA");
                bus.WriteDoubleWord(slaveStatus, repeatedStart);
                RunFor(150);
                Equal(RxCount, 0, "TXSTALL holds a master read until firmware writes SDATA");
                bus.WriteByte(slaveData, 0xa6);
                RunFor(90);
                Equal(bus.ReadDoubleWord(Data), 0xa6, "master receives the first target byte");
                RunFor(100);
                Equal(RxCount, 0, "TXSTALL holds the next byte independently");
                bus.WriteDoubleWord(slaveData, 0xb7);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), 0xb7, "master receives the second target byte");
                Equal(bus.ReadDoubleWord(slaveStatus), StopFlag, "STOP clears activity while latching target STOPIF");
                Expect(peer.SlaveIRQ.IsSet, "target STOP raises slave IRQ");
                bus.WriteDoubleWord(slaveStatus, StopFlag);
                Expect(!peer.SlaveIRQ.IsSet, "clearing STOPIF lowers slave IRQ");
                bus.WriteDoubleWord(Status, StopFlag);

                // External SCL clocks the target, even with its IPC clock gate closed.
                bus.WriteDoubleWord(slaveControl, 1);
                bus.WriteDoubleWord(peerClock, I2CClock & ~1u);
                Command(0x154);
                Command(0x48);
                Command(0x200);
                RunFor(190);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | RxReady | StopFlag),
                    addressValid | RxReady | StopFlag, "target receives while its own functional clock is gated");
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                Equal(bus.ReadDoubleWord(slaveControl), 0, "IPC reset disables the target");
                Equal(bus.ReadDoubleWord(slaveStatus), 0, "IPC reset clears target status");
                Expect(!peer.SlaveIRQ.IsSet, "IPC reset lowers target IRQ");
            }

            public void CheckTargetReadAcknowledgements()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveInterrupts = peerBase + 0x110;
                const uint slaveData = peerBase + 0x114, slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint active = 1u << 17, ignoreNack = 1u << 15, transmitStall = 1u << 7, transmitWhenIdle = 1u << 19;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveInterrupts, TxReady);
                bus.WriteDoubleWord(slaveControl, 1 | transmitStall);
                Command(0x155);
                Command(0x400);
                Command(0x600); // An already queued discard command still requests a following byte.
                RunFor(90);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The peer recognizes the read address");
                bus.WriteDoubleWord(slaveData, 0xa6);
                RunFor(90);
                Equal(bus.ReadDoubleWord(Data), 0xa6, "The peer supplies one byte to the first receive command");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | TxReady), BusBusy | active | TxReady,
                    "The master ACKs the first command because the next command also receives data");
                bus.WriteDoubleWord(slaveData, 0xb7);
                RunFor(90);
                Equal(RxCount, 0, "The adjacent command discards the last received byte");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | TxReady), BusBusy,
                    "The terminal master NACK ends target data activity before STOP");
                Expect(!peer.SlaveIRQ.IsSet, "A normal terminal NACK removes the direction-qualified TX IRQ");
                bus.WriteDoubleWord(slaveControl, 1 | transmitStall | transmitWhenIdle);
                Expect(peer.SlaveIRQ.IsSet, "TXCFG still reports an empty buffer after NACK");
                bus.WriteDoubleWord(slaveControl, 1 | transmitStall);

                Command(0x400);
                Command(0x200);
                bus.WriteDoubleWord(Status, OperationError);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), 0xff, "A late receive command cannot restart a target ended by NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | StopFlag), StopFlag,
                    "The addressed target still latches STOP after NACK");
                bus.WriteDoubleWord(slaveStatus, StopFlag);

                bus.WriteDoubleWord(slaveControl, 1 | transmitStall | ignoreNack);
                Command(0x155);
                Command(0x400);
                RunFor(90);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The next START selects the peer again");
                bus.WriteDoubleWord(slaveData, 0x30);
                RunFor(90);
                Equal(bus.ReadDoubleWord(Data), 0x30, "The peer transmits its first IGACK byte");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | TxReady), BusBusy | active | TxReady,
                    "IGACK leaves the target selected for data when the master NACKs");
                Expect(peer.SlaveIRQ.IsSet, "IGACK preserves the target request for another byte");
                Command(0x400);
                Command(0x200);
                bus.WriteDoubleWord(Status, OperationError);
                bus.WriteDoubleWord(slaveControl, 1 | transmitStall); // Honor the NACK after the final byte.
                bus.WriteDoubleWord(slaveData, 0x71);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), 0x71, "IGACK allows a following receive command after NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | StopFlag), StopFlag, "STOP ends the read after the final NACK");
                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveStatus, StopFlag);
                bus.WriteDoubleWord(slaveControl, 0);
            }

            public void CheckTargetManualAcknowledgement()
            {
                const uint peerBase = 0x40024000, slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveData = peerBase + 0x114, slaveAck = peerBase + 0x118;
                const uint slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint ackIf = 1u << 2, addressIf = 1u << 3, ackStall = 1u << 5;

                bus.WriteDoubleWord(Status, uint.MaxValue);
                bus.WriteDoubleWord(ClockControl + 4, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, 1 | ackStall);
                Equal(bus.ReadDoubleWord(slaveControl) & 0x70, 0x70, "ACKSTALL also enables address and RX stalls");
                bus.WriteDoubleWord(slaveInterrupts, ackIf);

                Command(0x154);
                Command(0x47);
                RunForNanoseconds(79999);
                Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | addressIf), 0, "address ACK request waits for its eight data bits");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | addressIf), ackIf | addressIf, "address raises ACKIF before ninth bit");
                Expect(peer.SlaveIRQ.IsSet, "ACKIE exposes the pending address ACK");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "software can examine address before sending ACK");
                bus.WriteDoubleWord(slaveStatus, ackIf);
                RunFor(200);
                Equal(TxCount, 1, "only SACK releases a manual ACK");
                Expect(peer.SlaveIRQ.IsSet, "reading address and writing SSTS retain the ACK request");

                bus.WriteDoubleWord(slaveAck, 0);
                Expect(!peer.SlaveIRQ.IsSet, "SACK write lowers ACK IRQ");
                RunForNanoseconds(89999); // Address ACK bit followed by eight data bits.
                Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | RxReady), 0, "data ACK request follows full address and eight data bits");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | RxReady), ackIf | RxReady, "data ready and ACK required at ninth bit");
                Equal(bus.ReadByte(slaveData), 0x47, "software can examine data before deciding ACK");
                bus.WriteDoubleWord(slaveAck, 1);
                RunForNanoseconds(9999);
                Equal(bus.ReadDoubleWord(Status) & Nack, 0, "master sees no NACK before its ninth bit completes");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack, "master sees selected NACK in the ninth bit");
                Equal(bus.ReadDoubleWord(slaveStatus) & StopFlag, 0, "target STOP flag stays clear on the NACK bit");
                RunFor(10);
                Equal(bus.ReadDoubleWord(slaveStatus) & StopFlag, StopFlag, "target observes the automatic STOP after NACK");
            }

            public void CheckTargetManualAckArbitration()
            {
                const uint peerClock = ClockControl + 4, slaveBase = 0x40024000;
                const uint slaveControl = slaveBase + 0x100, slaveStatus = slaveBase + 0x10c, slaveInterrupts = slaveBase + 0x110;
                const uint slaveAck = slaveBase + 0x118, slaveAddress = slaveBase + 0x11c, receivedAddress = slaveBase + 0x120;
                const uint ackRequested = 1u << 2, addressValid = 1u << 3, repeatedStart = 1u << 5, ackStall = 1u << 5;
                const uint arbitrationLost = 1u << 7, active = 1u << 17, startWrite = 0x154;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveInterrupts, arbitrationLost | repeatedStart);
                bus.WriteDoubleWord(slaveControl, 1 | ackStall);
                try
                {
                    Command(startWrite);
                    Command(0x42);
                    Command(startWrite);
                    Command(0x200);
                    RunFor(80);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The first START matches the target address");
                    bus.WriteDoubleWord(slaveAck, 1);
                    controller.SetExternalBusLines(clockLow: true, dataLow: true);
                    controller.SetExternalBusLines(clockLow: false, dataLow: true);
                    RunFor(10);
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack), BusBusy, "The master accepts the external low ACK");
                    Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | arbitrationLost), BusBusy | arbitrationLost,
                        "A dominant external ACK defeats the selected target's NACK");
                    Expect(peer.SlaveIRQ.IsSet, "ARBIE signals target arbitration loss");
                    controller.SetExternalBusLines(clockLow: false, dataLow: false);

                    bus.WriteDoubleWord(slaveStatus, arbitrationLost);
                    Equal(bus.ReadDoubleWord(slaveAck), 1, "Acknowledging ARBIF preserves the SACK selection");
                    Expect(!peer.SlaveIRQ.IsSet, "Acknowledging ARBIF lowers the IRQ");
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | ackRequested | repeatedStart | active), repeatedStart,
                        "The losing target ignores the old payload and observes the same-address repeated START");
                    Expect(peer.SlaveIRQ.IsSet, "RSIE signals the repeated START after arbitration loss");

                    RunFor(80);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (ackRequested | addressValid | active), ackRequested | addressValid | active,
                        "The new address reselects the target and requests a fresh ACK");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR publishes the repeated address");
                    bus.WriteDoubleWord(slaveAck, 0);
                    RunFor(20);
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), StopFlag, "The new ACK lets the queued STOP complete");
                }
                finally
                {
                    controller.SetExternalBusLines(clockLow: false, dataLow: false);
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                }
            }

            public void CheckTargetRejectsReadAddress()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveData = peerBase + 0x114;
                const uint slaveAck = peerBase + 0x118, slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint ackStall = 1u << 5, ignoreAck = 1u << 15, targetActive = 1u << 17;
                const uint startRead = 0x155, receive = 0x400, stop = 0x200, reply = 0x6b;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure(1 | ignoreAck);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveControl, 1 | ackStall);
                bus.WriteByte(slaveData, (byte)reply);

                Command(startRead);
                Command(receive);
                Command(stop);
                RunFor(80);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The peer reports the matched read address before the ACK decision");
                bus.WriteDoubleWord(slaveAck, 1);
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack), BusBusy, "The controller can continue because IGACK ignores the address NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | targetActive), BusBusy, "The peer transmitting state ends when it rejects the address");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), 0xff, "The controller samples released SDA instead of a reply from the rejecting peer");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), StopFlag, "The controller completes the transfer with STOP");

                bus.WriteDoubleWord(Control, 1);
                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveControl, 1);
                bus.WriteDoubleWord(slaveAck, 0);
                Command(startRead);
                Command(receive);
                Command(stop);
                RunFor(190);
                Equal(bus.ReadDoubleWord(Data), reply, "A later acknowledged read receives the reply left by the rejected address");
            }

            public void CheckTargetDMA()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveData = peerBase + 0x114, slaveAddresses = peerBase + 0x11c;
                const uint dmaRequestEnable = DmaBase + 0x18, dmaDone = DmaBase + 0x24;
                const uint rxBuffer = Destination + 0x20, txBuffer = Destination + 0x30, rxChannel = 1, txChannel = 2;
                const uint rxDma = 1u << 28, txDma = 1u << 29, rxStall = 1u << 6, txStall = 1u << 7;

                bus.WriteDoubleWord(Status, uint.MaxValue);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(DmaClockControl, 1);
                bus.WriteByte(rxBuffer, 0xcc);
                ConfigureByteDMA(rxChannel, 8, slaveData, 0, rxBuffer, 1, 2);
                bus.WriteDoubleWord(dmaRequestEnable, 1u << (int)rxChannel);
                bus.WriteDoubleWord(slaveControl, 1 | rxDma | rxStall);
                Command(0x154);
                Command(0x19);
                Command(0x2a);
                Command(0x200);
                RunForNanoseconds(179999);
                Equal(bus.ReadByte(rxBuffer), 0xcc, "target RX DMA waits until the first byte reaches SDATA");
                RunForNanoseconds(1);
                Equal(bus.ReadByte(rxBuffer), 0x19, "target RX DMA saves first byte");
                RunFor(100);
                Equal(bus.ReadByte(rxBuffer + 1), 0x2a, "target RX DMA saves second byte");
                Equal(bus.ReadDoubleWord(dmaDone) & (1u << (int)rxChannel), 1u << (int)rxChannel, "target RX DMA descriptor completes");
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "target receive DMA lets master complete STOP");
                bus.WriteDoubleWord(Status, StopFlag);
                bus.ReadDoubleWord(peerBase + 0x120); // Consume the completed transaction's address event.

                bus.WriteByte(txBuffer, 0xa7);
                bus.WriteByte(txBuffer + 1, 0xb8);
                bus.WriteByte(txBuffer + 2, 0xc9);
                ConfigureByteDMA(txChannel, 9, txBuffer, 1, slaveData, 0, 3);
                bus.WriteDoubleWord(dmaRequestEnable, 1u << (int)txChannel);
                bus.WriteDoubleWord(slaveControl, 1 | txDma | txStall);
                Command(0x155);
                Command(0x401);
                Command(0x200);
                RunForNanoseconds(269999);
                Equal(bus.ReadDoubleWord(dmaDone) & (1u << (int)txChannel), 1u << (int)txChannel,
                    "Target TX DMA can refill SDATA while the last byte is still shifting");
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & StopFlag, 0, "target TX DMA does not complete STOP early");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "target TX DMA refill does not delay STOP with an extra byte");
                Equal(RxCount, 2, "master clocks only the two requested bytes");
                Equal(bus.ReadDoubleWord(Data), 0xa7, "target TX DMA supplies first byte");
                Equal(bus.ReadDoubleWord(Data), 0xb8, "target TX DMA supplies second byte");
                Equal(bus.ReadDoubleWord(dmaDone) & (1u << (int)txChannel), 1u << (int)txChannel, "target TX DMA can stage one more byte than master reads");
            }

            public void CheckSimultaneousTargetDMA()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveData = peerBase + 0x114;
                const uint slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint dmaRequestEnable = DmaBase + 0x18, dmaDone = DmaBase + 0x24;
                const uint rxChannel = 0, txChannel = 1, channels = (1u << (int)rxChannel) | (1u << (int)txChannel);
                const uint txWhenIdle = 1u << 19, rxDMA = 1u << 28, txDMA = 1u << 29;
                const uint targetEnabled = 1 | txWhenIdle, scratch = Destination + 0x40;
                const byte old = 0xcc, incoming = 0x19;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                bus.WriteDoubleWord(ClockControl, I2CClock);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, targetEnabled);

                Command(0x154);
                Command(incoming);
                Command(0x200);
                RunFor(190);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "target accepted the write transaction");
                Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | TxReady | StopFlag),
                    RxReady | TxReady | StopFlag, "target RX and TX are ready with both DMA sources disabled");

                bus.WriteDoubleWord(DmaClockControl, 1);
                bus.WriteDoubleWord(dmaRequestEnable, 0);
                bus.WriteDoubleWord(dmaDone, channels);
                bus.WriteByte(scratch, old);
                ConfigureByteDMA(rxChannel, 8, slaveData, 0, scratch, 0, 1);
                ConfigureByteDMA(txChannel, 9, scratch, 0, slaveData, 0, 1);
                bus.WriteDoubleWord(dmaRequestEnable, channels);
                Equal(bus.ReadDoubleWord(dmaDone) & channels, 0, "neither channel runs while its I2C DMA source is disabled");

                bus.WriteDoubleWord(slaveControl, targetEnabled | rxDMA | txDMA);
                Equal(bus.ReadDoubleWord(dmaDone) & channels, channels, "one SCTRL write makes both DMA channels eligible");
                Equal(bus.ReadByte(scratch), incoming, "RX DMA saves the pending target byte");
                bus.WriteDoubleWord(slaveControl, targetEnabled);

                Command(0x155);
                Command(0x400);
                Command(0x200);
                RunFor(190);
                Equal(bus.ReadDoubleWord(Data), incoming, "higher-priority RX DMA updates scratch before TX DMA reads it");
                Equal(bus.ReadDoubleWord(Status) & (StopFlag | Nack), StopFlag, "master finishes reading the staged TX byte");
                bus.ReadDoubleWord(receivedAddress);
                bus.WriteDoubleWord(Status, StopFlag);
            }

            public void CheckTargetAddressModes()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, matchA = 1u << 9, matchB = 1u << 10;
                const uint addressA = 0x30, addressB = 0x32;
                var cases = new (uint Mode, uint SevenBitA, uint SevenBitB, uint TenBitA, uint TenBitB)[]
                {
                    (0, matchA, 0, 0, 0),
                    (1, 0, 0, matchA, 0),
                    (2, matchA, matchB, 0, 0),
                    (3, 0, 0, matchA, matchB),
                    (4, matchA, 0, 0, matchB),
                    (5, 0, matchB, matchA, 0),
                    (6, matchB, matchB, 0, 0),
                    (7, 0, 0, matchB, matchB),
                };
                controller.Reset();
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, (addressB << 17) | (addressA << 1));
                foreach(var entry in cases)
                {
                    bus.WriteDoubleWord(slaveControl, 1 | (entry.Mode << 16));
                    CheckAddress(addressA, tenBit: false, entry.SevenBitA, entry.Mode);
                    CheckAddress(addressB, tenBit: false, entry.SevenBitB, entry.Mode);
                    CheckAddress(addressA, tenBit: true, entry.TenBitA, entry.Mode);
                    CheckAddress(addressB, tenBit: true, entry.TenBitB, entry.Mode);
                }

                void CheckAddress(uint address, bool tenBit, uint match, uint mode)
                {
                    var description = $"ADDRCFG {mode}, {(tenBit ? 10 : 7)}-bit address 0x{address:x}";
                    Command(tenBit ? 0x1f0u : 0x100u | (address << 1));
                    if(tenBit)
                    {
                        Command(address);
                    }
                    RunFor(tenBit ? 190u : 100u);
                    Equal(bus.ReadDoubleWord(Status) & Nack, match == 0 ? Nack : 0, $"{description} acknowledgement");
                    Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | matchA | matchB),
                        match == 0 ? 0 : addressValid | match, $"{description} target flags");
                    if(match != 0)
                    {
                        Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | (address << 1), $"{description} received address");
                        bus.WriteDoubleWord(Status, OperationError);
                        Command(0x200);
                        RunFor(10);
                    }
                    bus.WriteDoubleWord(TxFifo, 1u << 15);
                    bus.WriteDoubleWord(Status, uint.MaxValue);
                }
            }

            public void CheckTenBitTargetTransfers()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110;
                const uint slaveData = peerBase + 0x114, slaveAck = peerBase + 0x118;
                const uint slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, ackRequested = 1u << 2, matchA = 1u << 9, matchB = 1u << 10;
                const uint sevenBitAddress = 0x2a, tenBitAddress = 0x32a;
                const uint start = 0x1f6, repeatedRead = 0x1f7, stop = 0x200;
                const uint addressFlags = addressValid | matchA | matchB | ackRequested;

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, (tenBitAddress << 17) | (sevenBitAddress << 1));
                bus.WriteDoubleWord(slaveControl, 1 | (4u << 16));

                Command(0x154);
                Command(stop);
                RunFor(100);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, addressValid | matchA, "mixed mode still matches 7-bit slot A");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "mixed mode preserves 7-bit SRADDR");
                bus.WriteDoubleWord(Status, StopFlag);

                Command(start);
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack), BusBusy, "target acknowledges its matching ten-bit prefix");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, 0, "prefix does not publish a full address");
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x2b);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack | StopFlag, "target rejects a nonmatching low byte");
                bus.WriteDoubleWord(Status, Nack | StopFlag);

                Command(repeatedRead);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack | StopFlag, "read header needs a selected ten-bit address");
                bus.WriteDoubleWord(Status, Nack | StopFlag);
                bus.WriteDoubleWord(slaveStatus, StopFlag);

                Command(start);
                Command(tenBitAddress & 0xff);
                Command(0x53);
                RunFor(270);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, addressValid | matchB, "full ten-bit address selects slot B");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | (tenBitAddress << 1), "SRADDR includes all ten write address bits");
                Equal(bus.ReadDoubleWord(slaveData), 0x53, "matching target receives the write payload");
                bus.WriteDoubleWord(Status, OperationError);
                Command(repeatedRead);
                RunFor(90);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8001 | (tenBitAddress << 1), "repeated read START retains the full target address");
                bus.WriteDoubleWord(slaveData, 0x6b);
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x400);
                Command(stop);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), 0x6b, "matching target supplies the read payload");
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), StopFlag, "ten-bit combined transfer finishes without NACK");
                bus.WriteDoubleWord(Status, StopFlag);

                bus.WriteDoubleWord(slaveControl, 1 | (4u << 16) | (1u << 5));
                Command(start);
                Command(tenBitAddress & 0xff);
                RunFor(169);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, 0, "manual ACK starts after all eight low-byte bits");
                RunFor(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, addressValid | matchB | ackRequested, "low address byte requests software ACK");
                bus.ReadDoubleWord(receivedAddress);
                bus.WriteDoubleWord(slaveAck, 1);
                RunFor(20);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack | StopFlag, "software NACK ends the ten-bit address transfer");
                bus.WriteDoubleWord(Status, Nack | StopFlag);

                const uint ignoreAck = 1u << 15;
                bus.WriteDoubleWord(Control, 1 | ignoreAck);
                Command(start);
                Command(tenBitAddress & 0xff);
                RunFor(170);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | (tenBitAddress << 1), "firmware can inspect the match before rejecting it");
                bus.WriteDoubleWord(slaveAck, 1);
                RunFor(10);
                Equal(bus.ReadDoubleWord(slaveStatus) & (1u << 17), 0, "NACK ends target address activity even with master IGACK");
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x91);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | ackRequested), 0, "the rejected target ignores following data");
                bus.WriteDoubleWord(Status, OperationError);
                Command(repeatedRead);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, 0, "an unacknowledged low address byte cannot authorize a repeated read");
                bus.WriteDoubleWord(Status, OperationError);
                Command(stop);
                RunFor(10);
                bus.WriteDoubleWord(Control, 1);
                bus.WriteDoubleWord(Status, StopFlag);

                bus.WriteDoubleWord(slaveAddresses, (0x200u << 17) | (0x1ffu << 1));
                bus.WriteDoubleWord(slaveControl, 1 | (7u << 16));
                bus.WriteDoubleWord(slaveInterrupts, matchB);
                bus.WriteDoubleWord(slaveAck, 0);
                Command(0x1f2);
                Command(0xff);
                Command(stop);
                RunFor(190);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, addressValid | matchB, "the ten-bit range uses the B match flag");
                Expect(peer.SlaveIRQ.IsSet, "the B match interrupt reports the lower endpoint of the ten-bit range");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x83fe, "ten-bit range accepts the first prefix and lower endpoint");
                Expect(!peer.SlaveIRQ.IsSet, "reading SRADDR clears the range match interrupt");
                bus.WriteDoubleWord(Status, StopFlag);
                Command(0x1f4);
                Command(0x00);
                Command(stop);
                RunFor(190);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, addressValid | matchB, "the upper endpoint also uses the B match flag");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8400, "ten-bit range accepts the second prefix and upper endpoint");

                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveAddresses, (0x32u << 17) | (0x30u << 1));
                bus.WriteDoubleWord(slaveControl, 1 | (6u << 16) | (1u << 20));
                Command(0x162);
                Command(0x71);
                Command(stop);
                RunFor(190);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressFlags | RxReady), addressValid | matchB | RxReady,
                    "the seven-bit range reports B and retains the received payload");
                Equal(bus.ReadDoubleWord(slaveData), 0x62, "RXCFG returns and consumes the matched address first");
                Expect(!peer.SlaveIRQ.IsSet, "consuming the address through SDATA clears the B match interrupt");
                Equal(bus.ReadDoubleWord(slaveData), 0x71, "the next SDATA read returns the retained payload");

                bus.WriteDoubleWord(Status, StopFlag);
                Command(0x166);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack | StopFlag, "the address above the seven-bit range is rejected");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, 0, "a range miss publishes no address or match flag");
            }

            public void CheckTargetGeneralCall()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveData = peerBase + 0x114;
                const uint receivedAddress = peerBase + 0x120;
                const uint generalCall = 1u << 11, generalCallEnable = 1u << 10;
                const uint addressValid = 1u << 3, matchA = 1u << 9, matchB = 1u << 10;
                const uint addressFlags = generalCall | addressValid | matchA | matchB;

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveControl, 1);
                bus.WriteDoubleWord(slaveInterrupts, generalCall);

                Command(0x100);
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack | StopFlag, "reset SADDR zero cannot override disabled general call");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, 0, "disabled general call raises no target address flags");
                bus.WriteDoubleWord(Status, Nack | StopFlag);

                bus.WriteDoubleWord(slaveControl, 1 | generalCallEnable);
                Command(0x301); // START byte with its prescribed NACK.
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), BusBusy, "START byte receives the expected NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, 0, "START byte leaves the general call and match flags clear");
                Expect(!peer.SlaveIRQ.IsSet, "START byte does not raise a general call IRQ");

                bus.WriteDoubleWord(Status, OperationError);
                Command(0x100);
                Command(0x57);
                Command(0x200);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressFlags, generalCall | addressValid, "general call uses its dedicated match flag");
                Expect(peer.SlaveIRQ.IsSet, "general call raises the enabled target IRQ");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8000, "general call reports valid write address zero");
                Expect(!peer.SlaveIRQ.IsSet, "consuming SRADDR releases the general call IRQ");
                RunFor(100);
                Equal(bus.ReadDoubleWord(slaveData), 0x57, "general call delivers its payload to the target");
                Equal(bus.ReadDoubleWord(slaveStatus) & StopFlag, StopFlag, "general call target observes STOP");
            }

            public void CheckTargetConditionInterrupts()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveAddresses = peerBase + 0x11c;
                const uint receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, repeatStart = 1u << 5, addressStall = 1u << 4;

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, 1 | addressStall);
                bus.WriteDoubleWord(slaveInterrupts, repeatStart | StopFlag);

                Command(0x154);
                Command(0x156); // Repeated START to the unassigned address 0x2b.
                RunFor(91);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | repeatStart), addressValid,
                    "ADRSTALL holds the queued repeated START before its bus edge");
                Expect(!peer.SlaveIRQ.IsSet, "queued repeated START does not raise IRQ during ADRSTALL");
                bus.ReadDoubleWord(receivedAddress);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | repeatStart), repeatStart,
                    "RSIF latches at the repeated START edge before the new address arrives");
                Expect(peer.SlaveIRQ.IsSet, "RSIE raises target IRQ at the repeated START edge");
                bus.WriteDoubleWord(slaveStatus, repeatStart);
                Expect(!peer.SlaveIRQ.IsSet, "writing RSIF releases the target IRQ during the next address byte");
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & Nack, Nack, "unassigned repeated address receives NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | repeatStart), 0,
                    "address completion cannot reassert the acknowledged START event");
                RunFor(10);
                bus.WriteDoubleWord(Status, Nack | StopFlag);

                Command(0x154);
                Command(0x200);
                RunFor(90);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "address-only transfer selects the target");
                RunForNanoseconds(9999);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), BusBusy, "target remains busy before the STOP edge");
                Expect(!peer.SlaveIRQ.IsSet, "STOP IRQ waits for the bus edge after an address-only transfer");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), StopFlag, "STOP edge clears BUSY and sets STOPIF");
                Expect(peer.SlaveIRQ.IsSet, "STOPIE raises IRQ after an address-only transfer");
            }

            public void CheckTargetEnableAfterStart()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveAddresses = peerBase + 0x11c;
                const uint receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, active = 1u << 17;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveInterrupts, addressValid);

                Command(0x154);
                RunFor(80);
                bus.WriteDoubleWord(slaveControl, 1);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | addressValid), BusBusy,
                    "Enabling SEN during an address observes bus occupancy");
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack), BusBusy | Nack,
                    "SEN enabled after START cannot acknowledge the address already on the bus");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | addressValid), BusBusy,
                    "The unobserved START leaves SRADDR invalid");
                Expect(!peer.SlaveIRQ.IsSet, "ADDRIE stays low when SEN missed the START");
                RunFor(10);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), 0,
                    "The NACK-induced STOP releases BUSY without an addressed-slave STOPIF");

                bus.WriteDoubleWord(Status, Nack | StopFlag);
                Command(0x154);
                Command(0x200);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | addressValid), BusBusy | active | addressValid,
                    "A fresh START with SEN enabled allows address recognition");
                Expect(peer.SlaveIRQ.IsSet, "ADDRIE signals the newly captured address");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR contains only the newly captured address");
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), StopFlag, "The new transaction completes with an ACK and STOP");
            }

            public void CheckTargetLowTimeout()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveData = peerBase + 0x114, slaveAck = peerBase + 0x118, slaveAddresses = peerBase + 0x11c;
                const uint receivedAddress = peerBase + 0x120;
                const uint ackStall = 1u << 5, ackRequested = 1u << 2, timeoutFlag = 1u << 8;
                const uint addressStall = 1u << 4, rxStall = 1u << 6, txStall = 1u << 7;

                void CheckTimeoutBoundary(string stall)
                {
                    RunForNanoseconds(63999);
                    Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, $"{stall} does not time out one nanosecond early");
                    RunForNanoseconds(1);
                    Equal(bus.ReadDoubleWord(Status) & (timeoutFlag | StopFlag), timeoutFlag, $"{stall} sets TOIF at 64 µs");
                    Expect(controller.MasterIRQ.IsSet, $"{stall} raises the master timeout IRQ");
                }

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(Timeout, 3); // 3 * 256 divided clock cycles at 12 MHz = 64 µs.
                bus.WriteDoubleWord(Interrupts, timeoutFlag);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, 1 | ackStall);

                Command(0x154);
                Command(0x200);
                RunFor(80);
                Equal(bus.ReadDoubleWord(slaveStatus) & ackRequested, ackRequested, "target starts stretching SCL before ACK");
                RunForNanoseconds(63999);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "TOIF stays clear before the programmed low interval");
                Expect(!controller.MasterIRQ.IsSet, "master timeout IRQ waits for the last divided clock cycle");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & (timeoutFlag | StopFlag), timeoutFlag, "continuous SCL low sets TOIF without completing STOP");
                Expect(controller.MasterIRQ.IsSet, "enabled line timeout raises master IRQ");
                bus.WriteDoubleWord(Status, timeoutFlag);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, timeoutFlag, "writing TOIF cannot clear a held-low condition");
                bus.WriteDoubleWord(slaveAck, 0);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, timeoutFlag, "ADRSTALL keeps the line low until the address is read");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "reading SRADDR releases the remaining hold on SCL");
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "TOIF clears on SCL release");
                Expect(!controller.MasterIRQ.IsSet, "SCL release lowers the master timeout IRQ");
                RunFor(19);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), 0, "pending ACK and STOP resume on their own clocks");
                RunFor(1);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), StopFlag, "STOP completes after the released ACK");

                bus.WriteDoubleWord(Status, StopFlag);
                Command(0x154);
                Command(0x200);
                RunFor(90);
                bus.ReadDoubleWord(receivedAddress);
                bus.WriteDoubleWord(slaveAck, 0);
                RunFor(64);
                Equal(bus.ReadDoubleWord(Status) & (timeoutFlag | StopFlag), StopFlag, "a short stretch cancels its timeout timer");

                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveControl, 1 | addressStall);
                Command(0x154);
                Command(0x200);
                RunFor(90);
                CheckTimeoutBoundary("ADRSTALL without ACKSTALL");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "reading the received address lets STOP proceed");
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "ADRSTALL timeout clears on SRADDR read");
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "STOP completes after the address hold");

                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveControl, 1 | rxStall);
                Command(0x154);
                Command(0xab);
                Command(0xcd);
                Command(0x200);
                RunFor(180);
                bus.ReadDoubleWord(receivedAddress);
                CheckTimeoutBoundary("RXSTALL");
                Equal(bus.ReadDoubleWord(slaveData), 0xab, "reading the occupied target RX buffer releases SCL");
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "RXSTALL timeout clears on SDATA read");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), BusBusy, "RXSTALL holds the queued STOP while SDATA remains full");
                Equal(bus.ReadDoubleWord(slaveData), 0xcd, "target receives the pending byte after SCL release");
                RunForNanoseconds(9999);
                Equal(bus.ReadDoubleWord(Status) & StopFlag, 0, "The STOP clock waits its full period after draining SDATA");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "STOP completes after the RX hold");

                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveControl, 1 | txStall);
                Command(0x155);
                Command(0x400);
                Command(0x200);
                RunFor(90);
                bus.ReadDoubleWord(receivedAddress);
                CheckTimeoutBoundary("TXSTALL");
                bus.WriteDoubleWord(slaveData, 0xef);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "TXSTALL timeout clears after filling SDATA");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Data), 0xef, "master receives the pending target byte after SCL release");
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "STOP completes after the TX hold");
            }

            public void CheckTargetTransmitStallBeforeStop()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveData = peerBase + 0x114;
                const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint transmitStall = 1u << 7, timeoutFlag = 1u << 8, active = 1u << 17;
                const uint masterFlags = BusBusy | timeoutFlag | StopFlag | Nack;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Timeout, 3); // 64 µs at the divided 12 MHz clock.
                bus.WriteDoubleWord(Interrupts, timeoutFlag);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveInterrupts, TxReady);
                BeginRead(1 | transmitStall);

                RunForNanoseconds(63_999);
                Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy, "TXSTALL holds a queued STOP after an ACKed read address");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy | timeoutFlag, "Empty target SDATA keeps SCL low for the full timeout");
                Equal(TxCount, 1, "The STOP command stays queued while SCL is stretched");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | TxReady | StopFlag), BusBusy | active | TxReady,
                    "The addressed transmitter still requests its first data byte before STOP");
                Expect(controller.MasterIRQ.IsSet && peer.SlaveIRQ.IsSet, "Both the master timeout and target TX request are visible");

                bus.WriteDoubleWord(slaveData, 0x80);
                Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy, "Writing SDATA releases the hold without completing STOP early");
                RunForNanoseconds(9_999);
                Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy, "STOP still needs its own clock after SCL is released");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterFlags, StopFlag, "The queued STOP settles after filling the target transmit buffer");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), StopFlag, "The target observes the same STOP");
                Expect(!controller.MasterIRQ.IsSet && !peer.SlaveIRQ.IsSet, "The timeout and TX request both clear");

                bus.WriteDoubleWord(Status, StopFlag);
                bus.WriteDoubleWord(slaveStatus, StopFlag);
                bus.WriteDoubleWord(slaveControl, 1u << 13); // TXRST clears the buffer before the control transfer.
                BeginRead(1);
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & masterFlags, StopFlag, "An empty target buffer does not hold SCL with TXSTALL clear");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), StopFlag, "The comparison transfer reaches its target STOP");

                void BeginRead(uint control)
                {
                    bus.WriteDoubleWord(slaveControl, control);
                    Command(0x155);
                    Command(0x200);
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The target acknowledges and publishes the read address");
                }
            }

            public void CheckPeerResetDuringRead()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveData = peerBase + 0x114;
                const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint payload = 0x82, transmitStall = 1u << 7, masterActive = 1u << 17;
                const uint empty = 1u << 16;

                RunTrial(31, 0x9f); // Three bits of 0x82, followed by five released SDA bits.
                RunTrial(81, payload); // All eight bits have been sampled before the ninth clock.

                void RunTrial(ulong resetAfterReadStarted, uint expected)
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock);
                    bus.WriteDoubleWord(slaveAddress, 0x54);
                    bus.WriteDoubleWord(slaveData, payload);
                    bus.WriteDoubleWord(slaveControl, 1 | transmitStall);
                    Command(0x155);
                    Command(0x401);
                    Command(0x200);
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The virtual target acknowledges the read address");
                    RunFor(resetAfterReadStarted);
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive), BusBusy | masterActive,
                        "The master is still clocking its first receive byte when the target is reset");
                    Equal(RxCount, 0, "The receive byte cannot enter RXFIFO before the ninth clock is completed");

                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    Equal(bus.ReadDoubleWord(slaveControl), 0, "IPC software reset disables the target");
                    Equal(bus.ReadDoubleWord(slaveStatus), 0, "IPC software reset clears the target flags");
                    Equal(bus.ReadDoubleWord(slaveData), empty, "IPC software reset leaves the target buffer empty");
                    RunFor(90 - resetAfterReadStarted);
                    Equal(RxCount, 1, "The first byte finishes on the original ninth clock");
                    Equal(bus.ReadDoubleWord(Data), expected, "The master retains bits clocked before the target reset");

                    RunFor(100);
                    Equal(bus.ReadDoubleWord(Data), 0xff, "A full byte clocked after target reset reads released SDA");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), StopFlag, "The master completes the original receive and STOP");
                    Equal(bus.ReadDoubleWord(slaveStatus), 0, "The reset target observes no new event from the old transfer");
                }
            }

            public void CheckPeerResetDuringManualAcknowledgement()
            {
                const uint peerClock = ClockControl + 4, slaveBase = 0x40024000;
                const uint slaveControl = slaveBase + 0x100, slaveAddress = slaveBase + 0x11c;
                const uint slaveAck = slaveBase + 0x118, receivedAddress = slaveBase + 0x120;
                const uint ackStall = 1u << 5, masterFlags = BusBusy | Nack | StopFlag;

                RunTrial(externalAck: false);
                RunTrial(externalAck: true);

                void RunTrial(bool externalAck)
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock);
                    bus.WriteDoubleWord(slaveAddress, 0x54);
                    bus.WriteDoubleWord(slaveControl, 1 | ackStall);
                    Command(0x154);
                    Command(0x200);
                    RunFor(80);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The address arrives before the manual ACK clock");
                    bus.WriteDoubleWord(slaveAck, externalAck ? 1u : 0u);

                    // Another participant holds SCL while the addressed target's output resets.
                    controller.SetExternalBusLines(clockLow: true, dataLow: externalAck);
                    try
                    {
                        bus.WriteDoubleWord(peerClock, I2CClock | 2);
                        RunFor(20);
                        Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy, "The external clock hold survives target reset");
                        Equal(TxCount, 1, "STOP stays queued until the ninth clock completes");

                        controller.SetExternalBusLines(clockLow: false, dataLow: externalAck);
                        RunForNanoseconds(9999);
                        Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy, "The resumed ninth clock has one nanosecond left");
                        RunForNanoseconds(1);
                        var expectedNack = externalAck ? 0 : Nack;
                        Equal(bus.ReadDoubleWord(Status) & masterFlags, BusBusy | expectedNack,
                            "The ninth clock samples SDA from the remaining bus participants after reset");
                        controller.SetExternalBusLines(clockLow: false, dataLow: false);
                        RunFor(10);
                        Equal(bus.ReadDoubleWord(Status) & masterFlags, StopFlag | expectedNack, "The master completes STOP after the sampled ACK or NACK");
                        Equal(TxCount, externalAck ? 0u : 1u, "Only an acknowledged address consumes the explicit STOP");
                    }
                    finally
                    {
                        controller.SetExternalBusLines(clockLow: false, dataLow: false);
                        bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    }
                }
            }

            public void CheckStartBusBusy()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint localSlaveControl = Base + 0x100, localSlaveStatus = Base + 0x10c;
                const uint peerMasterControl = peerBase, peerMasterStatus = peerBase + 0xc;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, active = 1u << 17, masterStart = 0x154;

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(Timeout, 0);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(localSlaveControl, 1);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(peerMasterControl, 1);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, 1);

                Command(masterStart);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, BusBusy, "master sets BUSY at START");
                Equal(bus.ReadDoubleWord(localSlaveStatus) & (BusBusy | active), BusBusy,
                    "the master's own target registers see bus occupancy without target activity");
                Equal(bus.ReadDoubleWord(peerMasterStatus) & (BusBusy | active), BusBusy,
                    "the target's master registers see the remote START without master activity");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | addressValid), BusBusy,
                    "target observes START before the address is available");
                RunForNanoseconds(89999);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | addressValid), BusBusy,
                    "target sees an occupied bus throughout the address byte");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | active | addressValid), BusBusy | active | addressValid,
                    "target becomes active at address completion");
                Equal(bus.ReadDoubleWord(peerMasterStatus) & (BusBusy | active), BusBusy,
                    "the peer remains a target while its master registers expose BUSY");
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x200);
                RunFor(10);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0, "STOP clears target BUSY");
                Equal(bus.ReadDoubleWord(peerMasterStatus) & (BusBusy | StopFlag), 0,
                    "remote STOP clears BUSY without a local master STOP event");
                Equal(bus.ReadDoubleWord(localSlaveStatus) & (BusBusy | StopFlag), 0,
                    "local STOP clears bus occupancy without a local target STOP event");
                bus.ReadDoubleWord(receivedAddress);
                bus.WriteDoubleWord(slaveStatus, StopFlag);
                bus.WriteDoubleWord(Status, StopFlag);

                Command(masterStart);
                RunFor(20);
                bus.WriteDoubleWord(TxFifo, 1u << 15);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), 0, "TX FIFO reset cancels the in-progress START");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | addressValid | StopFlag), 0,
                    "target clears BUSY when the master cancels START");
                RunFor(100);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "cancelled address timer cannot reach the target");

                Command(masterStart);
                RunFor(20);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "target observes the next fresh START");
                bus.WriteDoubleWord(Control, 0);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, 0, "disabling the master releases BUSY");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | addressValid | StopFlag), 0,
                    "target releases BUSY when MEN is cleared mid-address");
            }

            public void CheckTargetRepeatedStartDirection()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveInterrupts = peerBase + 0x110, slaveAddresses = peerBase + 0x11c;
                const uint receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, active = 1u << 17, repeatStart = 1u << 5;
                const uint transmitWhenIdle = 1u << 19;
                const uint addressPhaseFlags = BusBusy | active | addressValid | TxReady;

                bus.WriteDoubleWord(TxFifo, 1u << 15);
                Configure();
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, 1);
                bus.WriteDoubleWord(slaveInterrupts, TxReady);

                Command(0x155);
                RunFor(90);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "target starts in read direction");
                Expect(peer.SlaveIRQ.IsSet, "empty target TX buffer raises TXIE in read direction");

                bus.WriteDoubleWord(Status, OperationError);
                Command(0x154);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressPhaseFlags | repeatStart), BusBusy | repeatStart,
                    "repeated START ends target data activity before the new address");
                Expect(!peer.SlaveIRQ.IsSet, "old transmit direction releases TX IRQ at repeated START");
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressPhaseFlags, BusBusy | active | addressValid,
                    "new write direction keeps transmit flag clear after address matching");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR reports the new write direction");

                bus.WriteDoubleWord(Status, OperationError);
                Command(0x155);
                RunForNanoseconds(89999);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressPhaseFlags, BusBusy,
                    "read address in flight does not request a target transmit byte");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressPhaseFlags, addressPhaseFlags,
                    "target requests TX when the repeated read address matches");
                bus.ReadDoubleWord(receivedAddress);

                bus.WriteDoubleWord(slaveControl, 1 | transmitWhenIdle);
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x154);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressPhaseFlags, BusBusy | TxReady,
                    "TXCFG still exposes an empty TX buffer during the next address");
                bus.WriteDoubleWord(slaveControl, 1);
                Equal(bus.ReadDoubleWord(slaveStatus) & TxReady, 0, "disabling TXCFG restores direction qualification");
                bus.WriteDoubleWord(TxFifo, 1u << 15);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressPhaseFlags, BusBusy | active | TxReady,
                    "cancelling an in-progress repeated address restores the prior data phase");
                Expect(peer.SlaveIRQ.IsSet, "restored data phase raises TX IRQ again");
            }

            public void CheckReceiveMatchRearm()
            {
                const uint matchRegister = Base + 0x20, matchFlag = 1u << 9;
                const uint matchAny = 3u << 16, receiveMatchOnly = 1u << 25, fifoReset = 1u << 15;

                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(TxFifo, fifoReset);
                bus.WriteDoubleWord(RxFifo, fifoReset);
                bus.WriteDoubleWord(Status, uint.MaxValue);
                Configure();
                bus.WriteDoubleWord(matchRegister, (0x24u << 16) | 0x22);
                bus.WriteDoubleWord(Interrupts, matchFlag);
                bus.WriteDoubleWord(Control, 1 | matchAny | receiveMatchOnly);

                Command(0x1a0);
                Command(0x20); // Set the attached target's read pointer.
                Command(0x1a1);
                Command(0x405);
                RunFor(180);
                Command(0x200);

                RunFor(269);
                Equal(RxCount, 0, "RDMO discards received data before the first match");
                Equal(bus.ReadDoubleWord(Status) & matchFlag, 0, "nonmatching bytes leave MATIF clear");
                RunFor(91);
                Equal(bus.ReadDoubleWord(Status) & matchFlag, matchFlag, "first match sets MATIF");
                Expect(controller.MasterIRQ.IsSet, "MATIE raises IRQ for the first match");
                Equal(bus.ReadDoubleWord(Data), 0x22, "first matching byte enters the receive FIFO");

                bus.WriteDoubleWord(Status, matchFlag);
                Expect(!controller.MasterIRQ.IsSet, "MATIF W1C clears the match IRQ");
                RunFor(90);
                Equal(RxCount, 0, "MATIF W1C rearms RDMO and discards the next nonmatching byte");
                Equal(bus.ReadDoubleWord(Status) & matchFlag, 0, "discard after W1C leaves MATIF clear");
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & matchFlag, matchFlag, "second match sets MATIF again");
                Expect(controller.MasterIRQ.IsSet, "second match reasserts IRQ");
                RunFor(100);
                Equal(RxCount, 2, "RDMO admits the second matching byte and subsequent data");
                Equal(bus.ReadDoubleWord(Data), 0x24, "rematched byte enters the receive FIFO");
                Equal(bus.ReadDoubleWord(Data), 0x25, "later nonmatching byte is stored while MATIF is set");
                Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "matching transfer sends STOP");
            }

            public void CheckMaskedReceiveMatch()
            {
                const uint matchRegister = Base + 0x20, matchFlag = 1u << 9, receiveMatchOnly = 1u << 25;
                const uint firstMaskedMatch = 6u << 16, anyMaskedMatch = 7u << 16;
                const uint matchValue = 0x42, matchMask = 0xfe, byteCount = 4;
                var cases = new (uint Mode, uint Pointer, int MatchIndex)[]
                {
                    (firstMaskedMatch, 0x43, 0),
                    (firstMaskedMatch, 0x41, -1),
                    (anyMaskedMatch, 0x41, 1),
                };

                foreach(var (mode, pointer, matchIndex) in cases)
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(matchRegister, (matchMask << 16) | matchValue);
                    bus.WriteDoubleWord(Interrupts, matchFlag);
                    bus.WriteDoubleWord(Control, 1 | mode | receiveMatchOnly);

                    Command(0x1a0);
                    Command(pointer);
                    Command(0x1a1);
                    Command(0x400 | (byteCount - 1));
                    RunFor(180);
                    Command(0x200);
                    RunForNanoseconds(179999);
                    Equal(bus.ReadDoubleWord(Status) & matchFlag, 0, "MATIF stays clear before the first complete received byte");
                    Expect(!controller.MasterIRQ.IsSet, "The incomplete byte cannot raise the match IRQ");
                    RunForNanoseconds(1);

                    for(var index = 0; index < byteCount; index++)
                    {
                        if(index != 0)
                        {
                            RunFor(90);
                        }
                        var matched = matchIndex >= 0 && index >= matchIndex;
                        Equal(bus.ReadDoubleWord(Status) & matchFlag, matched ? matchFlag : 0,
                            $"MATCFG={mode >> 16} match after byte {index}");
                        Expect(controller.MasterIRQ.IsSet == matched, "MATIE follows the masked match flag");
                        Equal(RxCount, matched ? 1u : 0, "RDMO stores bytes once the masked comparison has matched");
                        if(matched)
                        {
                            Equal(bus.ReadDoubleWord(Data), pointer + (uint)index, "The receive FIFO exposes the unmasked byte");
                        }
                    }

                    RunFor(10);
                    Equal(bus.ReadDoubleWord(Status) & (StopFlag | BusBusy), StopFlag, "The masked receive transfer completes with STOP");
                    bus.WriteDoubleWord(Status, matchFlag);
                    Expect(!controller.MasterIRQ.IsSet, "Clearing MATIF releases the masked match interrupt");
                }
            }

            public void CheckRemoteBusIdleInterval()
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint peerTiming = peerBase + 4, peerFilter = peerBase + 8, peerStatus = peerBase + 0xc;
                const uint peerTxFifo = peerBase + 0x14, peerData = peerBase + 0x1c, peerTimeout = peerBase + 0x24;
                const uint slaveControl = 0x100, slaveAddresses = 0x11c, receivedAddress = 0x120;
                const uint active = 1u << 17, stop = 0x200;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Base + slaveAddresses, 0x56);
                bus.WriteDoubleWord(Base + slaveControl, 1);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(peerTiming, 0x3b3b0000);
                bus.WriteDoubleWord(peerFilter, 2);
                bus.WriteDoubleWord(peerTimeout, 12u << 16); // 1 µs of continuous bus idle at 12 MHz.
                bus.WriteDoubleWord(peerBase, 1);
                bus.WriteDoubleWord(peerBase + slaveAddresses, 0x54);
                bus.WriteDoubleWord(peerBase + slaveControl, 1);
                RunFor(1); // Qualify the peer's initial idle interval before testing a remote STOP.

                Command(0x154);
                Command(stop);
                RunFor(20);
                bus.WriteDoubleWord(peerData, 0x156);
                bus.WriteDoubleWord(peerData, stop);
                RunFor(79);
                Equal(bus.ReadDoubleWord(peerStatus) & (BusBusy | active), BusBusy,
                    "queued master START does not run while the other controller owns the bus");
                Equal((bus.ReadDoubleWord(peerTxFifo) >> 8) & 7, 2, "both local commands remain queued before remote STOP");
                RunFor(1);
                Equal(bus.ReadDoubleWord(peerStatus) & (BusBusy | active | StopFlag), 0,
                    "remote STOP releases BUSY and begins the idle interval without a local STOP flag");
                Equal(bus.ReadDoubleWord(peerBase + receivedAddress), 0x8054, "peer received the first remote address");

                RunForNanoseconds(500);
                Command(0x154);
                Command(stop);
                RunForNanoseconds(500);
                Equal(bus.ReadDoubleWord(peerStatus) & (BusBusy | active), BusBusy,
                    "another remote START cancels the unfinished bus-idle interval");
                RunForNanoseconds(99500);
                Equal(bus.ReadDoubleWord(peerStatus) & (BusBusy | active), 0, "second remote STOP restarts bus-idle qualification");
                RunForNanoseconds(999);
                Equal(bus.ReadDoubleWord(peerStatus) & (BusBusy | active), 0, "local START waits for the full bus-idle interval");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(peerStatus) & (BusBusy | active), BusBusy | active,
                    "local START runs after twelve divided clocks with both lines high");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | active), BusBusy, "previous master now observes the remote START");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Base + receivedAddress), 0x8056, "previous master matches as a target after the handoff");
                Equal(bus.ReadDoubleWord(peerStatus) & (StopFlag | Nack | BusBusy | active), StopFlag,
                    "new master completes its own address and STOP");
            }

            public void CheckHighSpeedTransmit()
            {
                const uint highSpeedClock = Base + 0x28, operationError = 1u << 11;
                const uint highSpeed = 1u << 11, stop = 0x200;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(highSpeedClock, 0xc7c3c0c0);
                Equal(bus.ReadDoubleWord(highSpeedClock), 0x07030000, "HSCLK keeps the six documented bits in each field");

                Command(0x308); // START with an Hs controller code and expected NACK.
                Command(highSpeed | 0x1a0);
                Command(highSpeed | 0x30);
                Command(highSpeed | 0x67);
                RunFor(90);
                Equal(TxCount, 3, "Hs controller code uses the normal SCL clock");
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), 0, "expected NACK lets the Hs START proceed");
                Command(stop);
                RunFor(18);
                Equal(TxCount, 2, "Hs address and first data byte each use nine 1 µs periods");
                RunForNanoseconds(8999);
                Equal(TxCount, 2, "tagged data byte stays queued until the nine Hs periods complete");
                RunForNanoseconds(1);
                Equal(TxCount, 1, "MDATA.HS data command completes without consuming the queued STOP");
                Equal(bus.ReadDoubleWord(Status) & (operationError | Nack | StopFlag), 0, "HS-tagged payload is a legal transmit command");
                RunFor(1);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "STOP completes in one Hs SCL period");
                bus.WriteDoubleWord(Status, StopFlag);

                Command(0x1a0);
                Command(0x30);
                Command(0x1a1);
                Command(0x400);
                RunFor(90);
                Command(stop);
                RunFor(280);
                Equal(bus.ReadDoubleWord(Data), 0x67, "normal readback sees the byte transmitted via MDATA.HS");
                Equal(bus.ReadDoubleWord(Status) & (operationError | Nack | StopFlag), StopFlag,
                    "readback completes after returning to the normal SCL clock");
            }

            public void CheckHighSpeedTarget()
            {
                const uint masterHsClock = Base + 0x28, peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveData = peerBase + 0x114, slaveAddresses = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, acknowledgementRequested = 1u << 2, ackStall = 1u << 5;
                const uint hsEnable = 1u << 22, dualSevenBit = 2u << 16, singleTenBit = 1u << 16;
                const uint controllerCode = 0x309, hsStart = 0x954, stop = 0x200;

                void CheckRejectedAddress()
                {
                    Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), Nack | StopFlag, "unqualified Hs address gets NACK and STOP");
                    Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "unqualified Hs address leaves SRADDR invalid");
                    bus.WriteDoubleWord(Status, Nack | StopFlag);
                }

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(masterHsClock, 0x07030000); // 1 µs per Hs SCL period.
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddresses, (0x08u << 16) | 0x54);
                bus.WriteDoubleWord(slaveControl, 1 | dualSevenBit);
                Command(controllerCode);
                Command(hsStart);
                RunFor(100);
                CheckRejectedAddress();

                bus.WriteDoubleWord(slaveControl, 1 | dualSevenBit | hsEnable | ackStall);
                Command(hsStart);
                RunFor(10);
                CheckRejectedAddress();

                Command(controllerCode);
                Command(hsStart);
                Command(0x857);
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), 0, "Hs controller code receives the expected NACK at the normal clock");
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | acknowledgementRequested), 0,
                    "controller code leaves address and ACK latches clear even when slot B overlaps it");
                RunFor(9);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | acknowledgementRequested), addressValid,
                    "Hs target recognizes the address without stretching before ACK");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "Hs address reports the write direction");
                RunFor(9);
                Equal(bus.ReadDoubleWord(slaveData), 0x57, "Hs write reaches the Yuntu target data register");
                Equal(bus.ReadDoubleWord(slaveStatus) & acknowledgementRequested, 0, "Hs write uses a full nine-clock byte");

                bus.WriteDoubleWord(Status, OperationError);
                Command(0x155);
                RunForNanoseconds(8999);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "another repeated START still takes nine Hs clocks");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "repeated START retains Hs and selects read direction");
                bus.WriteDoubleWord(slaveData, 0x6e);
                bus.WriteDoubleWord(Status, OperationError);
                Command(0x400);
                Command(stop);
                RunFor(10);
                Equal(bus.ReadDoubleWord(Data), 0x6e, "Hs read returns the Yuntu target byte");
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), StopFlag, "Hs combined transfer completes at the Hs clock");
                Equal(bus.ReadDoubleWord(slaveStatus) & StopFlag, StopFlag, "target sees STOP at the end of Hs mode");
                bus.WriteDoubleWord(Status, StopFlag);

                Command(hsStart);
                RunFor(10);
                CheckRejectedAddress();

                bus.WriteDoubleWord(slaveAddresses, 0x654);
                bus.WriteDoubleWord(slaveControl, 1 | singleTenBit | hsEnable);
                Command(controllerCode);
                Command(0x9f6);
                Command(0x82a);
                Command(stop);
                RunFor(99);
                Equal(bus.ReadDoubleWord(Status) & (Nack | BusBusy), BusBusy, "Hs target acknowledges a ten-bit prefix");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "Hs prefix is not a complete target address");
                RunFor(9);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8654, "Hs target matches the complete ten-bit address");
                RunFor(1);
                Equal(bus.ReadDoubleWord(Status) & (Nack | StopFlag), StopFlag, "Hs ten-bit address-only transfer sends STOP");
            }

            public void CheckReceiveMatchWithFullFifo()
            {
                const uint timeoutFlag = 1u << 8;
                StageReceiveMatchWithFullFifo(0x200);

                Equal(bus.ReadDoubleWord(Data), 0x40, "reading frees the oldest FIFO slot");
                Equal(RxCount, 4, "freed slot takes the staged matching byte");
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "accepting the staged byte clears TOIF");
                Expect(!controller.MasterIRQ.IsSet, "accepting the staged byte releases the timeout IRQ");
                for(var expected = 0x41u; expected <= 0x43; expected++)
                {
                    Equal(bus.ReadDoubleWord(Data), expected, "older FIFO bytes retain their order");
                }
                Equal(bus.ReadDoubleWord(Data), 0x46, "last FIFO entry is the recovered matching byte");
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "STOP concludes after storing the final match");
            }

            private void StageReceiveMatchWithFullFifo(uint nextCommand)
            {
                const uint matchRegister = Base + 0x20, matchFlag = 1u << 9, timeoutFlag = 1u << 8;
                const uint matchAny = 3u << 16, receiveMatchOnly = 1u << 25;

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(matchRegister, (0x46u << 16) | 0x40);
                bus.WriteDoubleWord(Timeout, 3);
                bus.WriteDoubleWord(Interrupts, timeoutFlag);
                bus.WriteDoubleWord(Control, 1 | matchAny | receiveMatchOnly);

                Command(0x1a0);
                Command(0x40);
                Command(0x1a1);
                Command(0x406);
                RunFor(180);
                Command(nextCommand);
                RunFor(450);
                Equal(RxCount, 4, "the first match opens RDMO and fills the receive FIFO");
                Equal(bus.ReadDoubleWord(Status) & matchFlag, matchFlag, "MATIF is set while the FIFO is full");

                bus.WriteDoubleWord(Status, matchFlag);
                RunFor(180);
                Equal(RxCount, 4, "filtering passes two nonmatching bytes without adding to the full FIFO");
                Equal(bus.ReadDoubleWord(Status) & (matchFlag | timeoutFlag), 0,
                    "discarded bytes keep SCL running with a full FIFO");
                RunFor(90);
                Equal(bus.ReadDoubleWord(Status) & (matchFlag | StopFlag), matchFlag,
                    "the final match holds the next command until the FIFO can accept the byte");
                Equal(RxCount, 4, "the matching byte waits outside the full FIFO");
                RunForNanoseconds(63999);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, "the new stretch starts when the matching byte arrives");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & timeoutFlag, timeoutFlag, "waiting to store the matching byte raises TOIF");
                Expect(controller.MasterIRQ.IsSet, "waiting to store the matching byte raises the enabled timeout IRQ");
            }

            public void CheckDiscardSkipsMatch()
            {
                const uint matchRegister = Base + 0x20, matchFlag = 1u << 9, receiveMatchOnly = 1u << 25;
                var cases = new (uint Mode, uint Match, uint Pointer, uint Count, uint ExpectedByte)[]
                {
                    (2, 0x00220020, 0x20, 1, 0x22), // The discarded 0x20 also matches.
                    (4, 0x00530052, 0x50, 2, 0x53), // The first eligible pair follows 0x50 and 0x51.
                };

                foreach(var (mode, match, pointer, count, expectedByte) in cases)
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(matchRegister, match);
                    bus.WriteDoubleWord(Interrupts, matchFlag);
                    bus.WriteDoubleWord(Control, 1 | (mode << 16) | receiveMatchOnly);

                    Command(0x1a0);
                    Command(pointer);
                    Command(0x1a1);
                    Command(0x601); // Receive and discard the two bytes before the data to match.
                    RunFor(180);
                    Command(0x400 | (count - 1));
                    Command(0x200);

                    RunFor(270);
                    Equal(RxCount, 0, "explicitly discarded bytes never enter the receive FIFO");
                    Equal(bus.ReadDoubleWord(Status) & matchFlag, 0, "explicitly discarded bytes do not set MATIF");
                    Expect(!controller.MasterIRQ.IsSet, "discarded bytes do not raise the match IRQ");
                    if(count == 2)
                    {
                        RunFor(90);
                        Equal(bus.ReadDoubleWord(Status) & matchFlag, 0, "first byte of the eligible pair waits for the second");
                        Equal(RxCount, 0, "RDMO still discards before the pair matches");
                    }
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(Status) & matchFlag, matchFlag, "first eligible data uses the first-data match positions");
                    Expect(controller.MasterIRQ.IsSet, "eligible data raises the match IRQ");
                    Equal(bus.ReadDoubleWord(Data), expectedByte, "matching eligible byte reaches the FIFO");
                    RunFor(10);
                    Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "STOP follows the receive and discard commands");
                }
            }

            public void CheckExternalBusLineTimeout(YuntuGPIO portA)
            {
                const ulong pinA2 = 0x40012008, pinA3 = 0x4001200c;
                const uint lineLowTimeout = 1u << 8, watchSda = 1u << 15;
                const uint sircDividedBySeven = 0x60201;
                bus.WriteDoubleWord(ClockControl, sircDividedBySeven | 2);
                bus.WriteDoubleWord(ClockControl, sircDividedBySeven);
                bus.WriteDoubleWord(pinA2, 3u << 8); // I2C0_SDA.
                bus.WriteDoubleWord(pinA3, 3u << 8); // I2C0_SCL.
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(Timeout, 3);
                bus.WriteDoubleWord(Interrupts, lineLowTimeout);
                bus.WriteDoubleWord(Control, 1);

                portA.OnGPIO(2, false);
                Command(0x1a1);
                Command(0x400);
                Command(0x200);
                RunForNanoseconds(449_000);
                Equal(TxCount, 3, "a low SDA pin blocks the first START");
                Equal(bus.ReadDoubleWord(Status) & lineLowTimeout, 0, "SDA is excluded from the low timeout by default");
                bus.WriteDoubleWord(Timeout, watchSda | 3); // 768 functional cycles, 448 us.
                RunForNanoseconds(447_999);
                Expect(!controller.MasterIRQ.IsSet, "SDA has not reached timeout one ns before the deadline");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "SDA asserts the timeout IRQ after exactly 768 functional cycles");
                bus.WriteDoubleWord(Status, lineLowTimeout);
                Expect(controller.MasterIRQ.IsSet, "TOIF stays set while SDA is low");
                bus.WriteDoubleWord(Timeout, watchSda);
                Expect(controller.MasterIRQ.IsSet, "Disabling the counter does not acknowledge an already detected low pin");
                bus.WriteDoubleWord(Timeout, 0);
                Equal(bus.ReadDoubleWord(Status) & lineLowTimeout, lineLowTimeout,
                    "Disabling SDA detection leaves a latched TOIF set while SDA is still low");
                Expect(controller.MasterIRQ.IsSet, "The latched timeout IRQ survives disabling its SDA detector");
                portA.OnGPIO(2, true);
                Expect(!controller.MasterIRQ.IsSet, "releasing SDA clears its timeout IRQ");
                RunFor(100);
                Equal(RxCount, 1, "releasing SDA lets the queued read complete");
                Equal(bus.ReadDoubleWord(Status) & (lineLowTimeout | BusBusy | StopFlag), StopFlag, "the read ends normally with STOP");

                bus.WriteDoubleWord(Timeout, 3);
                portA.OnGPIO(3, false);
                RunForNanoseconds(123_456);
                bus.WriteDoubleWord(ClockControl, sircDividedBySeven & ~1u);
                RunForNanoseconds(500_000);
                bus.WriteDoubleWord(ClockControl, sircDividedBySeven);
                RunForNanoseconds(324_543);
                Expect(!controller.MasterIRQ.IsSet, "The gate preserves the unfinished SCL-low deadline");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "SCL can time out after 448 us of clock activity while the master is idle");
                bus.WriteDoubleWord(pinA3, 1u << 8);
                Expect(!controller.MasterIRQ.IsSet, "remuxing SCL disconnects the low external level");
            }

            public void CheckMasterTimeoutSurvivesDisable(YuntuGPIO portA)
            {
                const uint sircDividedBySix = 0x50201, lineLowTimeout = 1u << 8;
                const uint sclMux = 0x4001200c, portInput = 0x40011010, scl = 1u << 3;

                bus.WriteDoubleWord(ClockControl, sircDividedBySix | 2);
                bus.WriteDoubleWord(ClockControl, sircDividedBySix);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(sclMux, 3u << 8);
                bus.WriteDoubleWord(Timeout, 1); // 256 functional cycles at 2 MHz.
                bus.WriteDoubleWord(Interrupts, lineLowTimeout);
                bus.WriteDoubleWord(Control, 1);

                portA.OnGPIO(3, false);
                RunFor(128);
                Equal(bus.ReadDoubleWord(Status) & lineLowTimeout, lineLowTimeout, "SCL low sets TOIF before master disable");
                Expect(controller.MasterIRQ.IsSet, "TOIE reports the SCL timeout");
                bus.WriteDoubleWord(Control, 0);
                Equal(bus.ReadDoubleWord(portInput) & scl, 0, "The external drive keeps SCL low while MEN is clear");
                Equal(bus.ReadDoubleWord(Status) & lineLowTimeout, lineLowTimeout, "Clearing MEN preserves TOIF while SCL remains low");
                Expect(!controller.MasterIRQ.IsSet, "The disabled master masks the latched timeout interrupt");

                bus.WriteDoubleWord(Control, 1);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | lineLowTimeout), BusBusy | lineLowTimeout,
                    "Re-enabling MEN immediately observes the held bus and latched timeout");
                Expect(controller.MasterIRQ.IsSet, "Re-enabling MEN restores the pending timeout interrupt");
                portA.OnGPIO(3, true);
                Equal(bus.ReadDoubleWord(portInput) & scl, scl, "The external release returns SCL high");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | lineLowTimeout), 0, "SCL high clears the timeout and releases the bus");
                Expect(!controller.MasterIRQ.IsSet, "SCL release lowers the timeout interrupt");

                portA.OnGPIO(3, false);
                RunFor(128);
                Equal(bus.ReadDoubleWord(Status) & lineLowTimeout, lineLowTimeout, "A new SCL low interval latches TOIF again");
                bus.WriteDoubleWord(ClockControl, sircDividedBySix | 2);
                Equal(bus.ReadDoubleWord(portInput) & scl, 0, "The IPC reset leaves the external SCL level low");
                Equal(bus.ReadDoubleWord(Status) & lineLowTimeout, 0, "The IPC reset clears TOIF while SCL stays low");
                Expect(!controller.MasterIRQ.IsSet, "The reset master leaves its IRQ low");
                portA.OnGPIO(3, true);
            }

            public void CheckExternalClockStretch(YuntuGPIO portA)
            {
                const uint sirc = 0x201, lineLowTimeout = 1u << 8, masterActive = 1u << 17;
                bus.WriteDoubleWord(ClockControl, sirc | 2);
                bus.WriteDoubleWord(ClockControl, sirc);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);
                bus.WriteDoubleWord(Timeout, (12u << 16) | 3); // 1 us idle, 64 us line-low timeout.
                bus.WriteDoubleWord(Interrupts, lineLowTimeout);
                bus.WriteDoubleWord(Control, 1);

                portA.OnGPIO(2, false);
                Command(0x1a1);
                Command(0x400);
                Command(0x200);
                portA.OnGPIO(2, true);
                RunForNanoseconds(500);
                portA.OnGPIO(3, false);
                RunForNanoseconds(1000);
                Equal(bus.ReadDoubleWord(Status) & (masterActive | BusBusy), BusBusy, "SCL falling restarts the initial idle window");
                portA.OnGPIO(3, true);
                RunForNanoseconds(999);
                Equal(bus.ReadDoubleWord(Status) & masterActive, 0, "START still waits before a full idle interval");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterActive, masterActive, "START begins after both pins stay high for 1 us");

                RunForNanoseconds(1000);
                portA.OnGPIO(3, false);
                RunForNanoseconds(63_999);
                Expect(!controller.MasterIRQ.IsSet, "External clock stretch has not reached the timeout");
                Equal(TxCount, 3, "External SCL holds the unfinished address in the queue");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "External clock stretch raises TOIF during the address");
                portA.OnGPIO(3, true);
                Expect(!controller.MasterIRQ.IsSet, "Releasing SCL clears TOIF during the transaction");
                RunForNanoseconds(1999);
                Equal(TxCount, 3, "The resumed address retains its remaining clocks");
                RunForNanoseconds(1);
                Equal(TxCount, 1, "The address finishes and the controller consumes the receive command");
                RunFor(5);
                Equal(RxCount, 1, "The target byte arrives after releasing SCL");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "STOP releases the bus after the stalled read");

                bus.WriteDoubleWord(ClockControl, sirc | 2);
                bus.WriteDoubleWord(ClockControl, sirc);
                bus.WriteDoubleWord(Timeout, 3);
                bus.WriteDoubleWord(Interrupts, lineLowTimeout);
                bus.WriteDoubleWord(Control, 1);
                Command(0x1a0);
                RunForNanoseconds(3000);
                Equal(bus.ReadDoubleWord(Status) & OperationError, OperationError, "TX underrun starts an internal SCL hold");
                RunForNanoseconds(19_000);
                portA.OnGPIO(3, false);
                Command(0x200);
                bus.WriteDoubleWord(Status, OperationError);
                RunForNanoseconds(44_999);
                Expect(!controller.MasterIRQ.IsSet, "The continuous internal and external clock hold is one ns short of timeout");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "External SCL keeps the deadline that began at TX underrun");
                portA.OnGPIO(3, true);
                RunFor(1);
                Equal(bus.ReadDoubleWord(Status) & (lineLowTimeout | BusBusy | StopFlag), StopFlag,
                    "Releasing the shared line clears TOIF and runs the queued STOP");
            }

            public void CheckCommandStopWithHeldSDA(YuntuGPIO portA)
            {
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint sdaMux = 0x40012008, arbitrationLost = 1u << 7, autoStopEnable = 1u << 14;
                const uint statusFlags = BusBusy | arbitrationLost | Nack | StopFlag;
                var previousMux = bus.ReadDoubleWord(sdaMux);
                try
                {
                    RunTrial(automaticStop: false);
                    RunTrial(automaticStop: true);
                }
                finally
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    bus.WriteDoubleWord(sdaMux, previousMux);
                    portA.ReleaseExternalInput(2);
                }

                void RunTrial(bool automaticStop)
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock);
                    portA.OnGPIO(2, true);
                    bus.WriteDoubleWord(sdaMux, 3u << 8);
                    Configure(1 | (automaticStop ? autoStopEnable : 0));
                    bus.WriteDoubleWord(Interrupts, arbitrationLost | StopFlag);
                    bus.WriteDoubleWord(slaveAddress, 0x54);
                    bus.WriteDoubleWord(slaveControl, 1);

                    Command(0x154);
                    if(!automaticStop)
                    {
                        Command(0x200);
                    }
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The ordinary target ACKs the address before STOP");

                    RunFor(2);
                    portA.OnGPIO(2, false);
                    RunForNanoseconds(7_999);
                    Equal(bus.ReadDoubleWord(Status) & statusFlags, BusBusy, "STOP remains pending through its preparation interval");
                    Expect(!controller.MasterIRQ.IsSet, "No bus condition interrupt arrives before the STOP deadline");
                    RunForNanoseconds(1);
                    Equal(bus.ReadDoubleWord(Status) & statusFlags, BusBusy | arbitrationLost,
                        "SDA held low prevents STOP and raises arbitration loss in command mode");
                    Equal(TxCount, automaticStop ? 0u : 1u, "An interrupted explicit STOP remains in the command FIFO");
                    Equal(bus.ReadDoubleWord(slaveStatus) & StopFlag, 0, "The target observes no STOP from the interrupted controller");
                    Expect(controller.MasterIRQ.IsSet, "ARBIE reports the failed STOP attempt");

                    portA.OnGPIO(2, true);
                    Equal(bus.ReadDoubleWord(Status) & statusFlags, arbitrationLost,
                        "The external SDA rise clears BUSY while ARBIF remains pending");
                    bus.WriteDoubleWord(TxFifo, 1u << 15);
                    bus.WriteDoubleWord(Status, arbitrationLost);
                    Expect(!controller.MasterIRQ.IsSet, "Firmware acknowledges the arbitration loss");
                }
            }

            public void CheckUltraFastTransmit(YuntuGPIO portA)
            {
                const ulong sdaMux = 0x40012008, sclMux = 0x4001200c;
                const int sda = 2, scl = 3;
                const uint i2cFunction = 3u << 8, masterEnable = 1;
                const uint pushPull = 1u << 8, outputOnly = 1u << 9, ignoreNack = 1u << 15;
                const uint arbitrationLost = 1u << 7, lineLowTimeout = 1u << 8, masterActive = 1u << 17;
                const uint watchSda = 1u << 15;
                const uint receiveOrError = RxReady | Nack | arbitrationLost | lineLowTimeout | OperationError;
                const byte targetOffset = 0xd0, normalPayload = 0x5a, ultraFastPayload = 0xa5;

                bus.WriteDoubleWord(sdaMux, i2cFunction);
                bus.WriteDoubleWord(sclMux, i2cFunction);
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);
                var initialStops = target.Transmissions;
                var initialReads = target.ReadRequests;

                void StartWriteWithHeldPins(uint mode, byte payload)
                {
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    Configure(mode);
                    bus.WriteDoubleWord(Timeout, watchSda | 3); // 64 µs at the divided 12 MHz clock.
                    bus.WriteDoubleWord(Interrupts, receiveOrError);
                    Command(0x1a0);
                    Command(targetOffset);
                    Command(payload);
                    Command(0x200);
                    RunFor(100); // The 90 µs address is done and the first payload byte is in progress.
                    Equal(TxCount, 3, "The address completes before the external hold begins");
                    portA.OnGPIO(scl, false);
                    portA.OnGPIO(sda, false);
                }

                void CheckCompletedWrite(byte payload, uint stops)
                {
                    Equal(TxCount, 0, "The write executes all queued commands");
                    Equal(RxCount, 0, "The write leaves the receive FIFO empty");
                    Equal(bus.ReadDoubleWord(Status) & (receiveOrError | StopFlag | BusBusy | masterActive), StopFlag,
                        "The write completes with STOP and no receive or error flags");
                    Expect(!controller.MasterIRQ.IsSet, "The completed write has no receive or error IRQ");
                    Equal(target.Transmissions, stops, "The target observes one STOP per completed transaction");
                    Equal(target.ReadRequests, initialReads, "The master does not request receive data during a write");
                    Equal(target.Peek(targetOffset), payload, "The target stores the transmitted payload");
                }

                StartWriteWithHeldPins(masterEnable, normalPayload);
                RunFor(180);
                Equal(TxCount, 3, "Normal open-drain mode waits for the external SCL hold");
                Equal(bus.ReadDoubleWord(Status) & (lineLowTimeout | StopFlag), lineLowTimeout,
                    "The normal write reports the prolonged SCL hold without sending STOP");
                Expect(controller.MasterIRQ.IsSet, "The normal write raises the line timeout IRQ");
                Equal(target.Transmissions, initialStops, "The target has not received STOP while normal mode is held");
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);
                RunFor(180);
                CheckCompletedWrite(normalPayload, initialStops + 1);

                const uint ultraFastControl = masterEnable | pushPull | outputOnly | ignoreNack;
                StartWriteWithHeldPins(ultraFastControl, ultraFastPayload);
                RunFor(179);
                Equal(bus.ReadDoubleWord(Status) & (receiveOrError | StopFlag), 0,
                    "Ultra Fast mode keeps its write timing without sampling the held lines");
                Equal(target.Transmissions, initialStops + 1, "Ultra Fast STOP is still pending one µs before its deadline");
                RunFor(1);
                CheckCompletedWrite(ultraFastPayload, initialStops + 2);
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);

                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint targetControl = peerBase + 0x100, targetStatus = peerBase + 0x10c;
                const uint targetData = peerBase + 0x114, targetAddress = peerBase + 0x11c;
                const uint ackStall = 1u << 5, ackRequested = 1u << 2;
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(targetAddress, 0x54);
                bus.WriteDoubleWord(targetControl, 1 | ackStall);
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure(0);
                bus.WriteDoubleWord(Timeout, (12u << 16) | watchSda | 3); // 1 µs initial idle interval.
                portA.OnGPIO(sda, false);
                portA.OnGPIO(scl, false);
                bus.WriteDoubleWord(Control, ultraFastControl);
                Command(0x154);
                Command(ultraFastPayload);
                Command(0x200);
                RunForNanoseconds(999);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive), BusBusy, "Ultra-Fast START waits for the programmed idle interval");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive), BusBusy | masterActive,
                    "Held input pins do not defer Ultra-Fast START after idle qualification");
                RunFor(90);
                Equal(bus.ReadDoubleWord(targetStatus) & ackRequested, 0, "Ultra-Fast address has no target ACK request");
                RunFor(100);
                Equal(bus.ReadDoubleWord(targetData), ultraFastPayload, "A target configured to stretch still receives the Ultra-Fast write");
                Equal(bus.ReadDoubleWord(targetStatus) & StopFlag, StopFlag, "The target observes STOP without servicing ACK or address stalls");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive | receiveOrError | StopFlag), StopFlag,
                    "Ultra-Fast master finishes while input pins remain low");
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure(ultraFastControl);
                Command(0x1a1);
                Command(0x400);
                RunFor(180);
                Equal(RxCount, 0, "An Ultra-Fast receive command does not fill the master RX FIFO");
                Equal(target.ReadRequests, initialReads, "An Ultra-Fast read does not reach the attached target");
            }

            public void CheckExternalLineFilter(YuntuGPIO portA)
            {
                const uint sirc = 0x201, lineLowTimeout = 1u << 8;
                bus.WriteDoubleWord(ClockControl, sirc | 2);
                bus.WriteDoubleWord(ClockControl, sirc);
                bus.WriteDoubleWord(Filter, 2u << 24); // Reject pulses up to two functional cycles on SCL.
                bus.WriteDoubleWord(Timeout, 3);
                bus.WriteDoubleWord(Interrupts, lineLowTimeout);
                bus.WriteDoubleWord(Control, 1);

                portA.OnGPIO(3, false);
                RunForNanoseconds(160);
                portA.OnGPIO(3, true);
                RunForNanoseconds(64_300);
                Expect(!controller.MasterIRQ.IsSet, "A pulse shorter than two clocks never starts the low timeout");

                portA.OnGPIO(3, false);
                RunForNanoseconds(64_249);
                Expect(!controller.MasterIRQ.IsSet, "The low timeout starts after the three-clock input qualification");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "The qualified SCL low reaches the timeout");
                portA.OnGPIO(3, true);
                RunForNanoseconds(249);
                Expect(controller.MasterIRQ.IsSet, "The release waits for the same three-clock filter");
                RunForNanoseconds(1);
                Expect(!controller.MasterIRQ.IsSet, "A qualified high level clears TOIF");
                bus.WriteDoubleWord(0x4001200c, 0);
            }

            public void CheckCoincidentFilteredRiseAfterGate(YuntuGPIO portA)
            {
                const uint sircDividedByFive = 0x40201, lineLowTimeout = 1u << 8;
                const uint sdaControl = 0x40012008, sclControl = 0x4001200c, i2cPullUp = (3u << 8) | 3u;
                const uint observedFlags = BusBusy | lineLowTimeout;
                const int sda = 2, scl = 3;
                bus.WriteDoubleWord(ClockControl, sircDividedByFive | 2);
                bus.WriteDoubleWord(ClockControl, sircDividedByFive);
                portA.ReleaseExternalInput(sda);
                portA.ReleaseExternalInput(scl);
                bus.WriteDoubleWord(sdaControl, i2cPullUp);
                bus.WriteDoubleWord(sclControl, i2cPullUp);
                bus.WriteDoubleWord(Filter, 0x01040000); // Two functional cycles on SCL and five on SDA.
                bus.WriteDoubleWord(Timeout, 1);
                bus.WriteDoubleWord(Control, 1);

                try
                {
                    portA.OnGPIO(sda, false);
                    RunForNanoseconds(2_084);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, BusBusy, "a qualified external START makes the bus busy");
                    portA.OnGPIO(scl, false);
                    RunForNanoseconds(110_000);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, observedFlags, "the prolonged external SCL low qualifies and times out");

                    // SDA leads SCL by exactly three functional cycles, so their five- and
                    // two-cycle filters both expire at 2083 1/3 ns of active time.
                    portA.ReleaseExternalInput(sda);
                    RunForNanoseconds(1_250);
                    portA.ReleaseExternalInput(scl);
                    RunForNanoseconds(251);
                    bus.WriteDoubleWord(ClockControl, sircDividedByFive & ~1u);
                    RunForNanoseconds(666);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, observedFlags, "the paused filters leave SCL low and the bus busy");
                    bus.WriteDoubleWord(ClockControl, sircDividedByFive);
                    RunForNanoseconds(582);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, observedFlags, "both filter deadlines are still pending at 2749 ns");
                    RunForNanoseconds(1);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, BusBusy,
                        "the coincident qualified rise at 2750 ns clears the SCL timeout and keeps the bus busy");

                    portA.OnGPIO(scl, false);
                    RunForNanoseconds(834);
                    portA.OnGPIO(sda, false);
                    RunForNanoseconds(2_084);
                    portA.ReleaseExternalInput(scl);
                    RunForNanoseconds(2_000);
                    portA.ReleaseExternalInput(sda);
                    RunForNanoseconds(2_083);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, BusBusy, "an actual STOP waits for SDA qualification with SCL high");
                    RunForNanoseconds(1);
                    Equal(bus.ReadDoubleWord(Status) & observedFlags, 0, "the later qualified STOP releases the bus");
                }
                finally
                {
                    bus.WriteDoubleWord(ClockControl, sircDividedByFive | 2);
                    bus.WriteDoubleWord(sdaControl, 0);
                    bus.WriteDoubleWord(sclControl, 0);
                    portA.ReleaseExternalInput(sda);
                    portA.ReleaseExternalInput(scl);
                }
            }

            public void CheckFilterRearmedAtExpiry(YuntuGPIO portA)
            {
                const uint sircDividedByTwelve = 0xb0201, busClockOnly = 1, lineLowTimeout = 1u << 8;
                const uint sdaControl = 0x40012008, sclControl = 0x4001200c, i2cPullUp = (3u << 8) | 3u;
                const uint sdaFilter = 2u << 16, targetEnableWithFilter = 5;
                const uint slaveControl = Base + 0x100, slaveFilter = Base + 0x108, slaveStatus = Base + 0x10c;
                const int sda = 2, scl = 3;
                bus.WriteDoubleWord(ClockControl, sircDividedByTwelve | 2);
                bus.WriteDoubleWord(ClockControl, sircDividedByTwelve);
                portA.ReleaseExternalInput(sda);
                portA.ReleaseExternalInput(scl);
                bus.WriteDoubleWord(sdaControl, i2cPullUp);
                bus.WriteDoubleWord(sclControl, i2cPullUp);
                bus.WriteDoubleWord(Filter, sdaFilter);
                bus.WriteDoubleWord(Timeout, 1);
                bus.WriteDoubleWord(Interrupts, lineLowTimeout);
                bus.WriteDoubleWord(Control, 1);

                var rearmed = false;
                controller.MasterIRQ.AddStateChangedHook(RearmOnTimeout);
                try
                {
                    portA.OnGPIO(scl, false);
                    RunForNanoseconds(253_000);
                    portA.OnGPIO(sda, false);
                    // The three-cycle SDA qualification and 256-cycle SCL timeout expire together.
                    RunForNanoseconds(2_999);
                    Expect(!rearmed, "the SDA filter and SCL timeout have one nanosecond before their shared deadline");
                    RunForNanoseconds(1);
                    Expect(rearmed, "the SCL timeout reset and rearmed the SDA filter at the shared deadline");
                    Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0,
                        "a stale SDA expiry cannot publish a new START while its functional clock is stopped");

                    bus.WriteDoubleWord(ClockControl, sircDividedByTwelve);
                    RunForNanoseconds(2_999);
                    Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0,
                        "the fresh SDA filter has one nanosecond left after restoring its clock");
                    RunForNanoseconds(1);
                    Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy,
                        "only the newly qualified SDA falling edge makes the target bus busy");
                }
                finally
                {
                    controller.MasterIRQ.RemoveStateChangedHook(RearmOnTimeout);
                    bus.WriteDoubleWord(ClockControl, sircDividedByTwelve | 2);
                    bus.WriteDoubleWord(sdaControl, 0);
                    bus.WriteDoubleWord(sclControl, 0);
                    portA.ReleaseExternalInput(sda);
                    portA.ReleaseExternalInput(scl);
                }

                void RearmOnTimeout(bool asserted)
                {
                    if(!asserted || rearmed)
                    {
                        return;
                    }
                    rearmed = true;
                    bus.WriteDoubleWord(ClockControl, sircDividedByTwelve | 2);
                    bus.WriteDoubleWord(ClockControl, busClockOnly);
                    portA.ReleaseExternalInput(sda);
                    portA.ReleaseExternalInput(scl);
                    bus.WriteDoubleWord(slaveFilter, sdaFilter);
                    bus.WriteDoubleWord(slaveControl, targetEnableWithFilter);
                    portA.OnGPIO(sda, false);
                }
            }

            public void CheckLineLowTimeoutReplacementAtExpiry()
            {
                const uint sircDividedByTwelve = 0xb0201, lineLowTimeout = 1u << 8;
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;

                RunTrial(replaceTimeout: true);
                RunTrial(replaceTimeout: false);

                void RunTrial(bool replaceTimeout)
                {
                    SetUp(Base, ClockControl);
                    SetUp(peerBase, peerClock);
                    (uint Base, uint Clock, YuntuI2C Device)? gated = null;
                    controller.MasterIRQ.AddStateChangedHook(OnControllerTimeout);
                    peer.MasterIRQ.AddStateChangedHook(OnPeerTimeout);
                    try
                    {
                        controller.SetExternalBusLines(clockLow: true, dataLow: false);
                        peer.SetExternalBusLines(clockLow: true, dataLow: false);
                        RunForNanoseconds(255_999);
                        Expect(!gated.HasValue, "Both SCL-low timeouts are pending one ns before their shared deadline");
                        RunForNanoseconds(1);
                        Expect(gated.HasValue, "The first expiry gates the other I2C at the shared deadline");
                        var (gatedBase, gatedClock, gatedDevice) = gated.Value;
                        var gatedStatus = gatedBase + (Status - Base);
                        var expectedFlag = replaceTimeout ? 0u : lineLowTimeout;
                        Equal(bus.ReadDoubleWord(gatedStatus) & lineLowTimeout, expectedFlag,
                            replaceTimeout ? "The queued expiry cannot complete the replacement timeout" : "Closing only the gate preserves the due expiry");
                        Expect(!gatedDevice.MasterIRQ.IsSet, "The closed gate masks the timeout IRQ");

                        bus.WriteDoubleWord(gatedClock, sircDividedByTwelve);
                        if(replaceTimeout)
                        {
                            RunForNanoseconds(511_999);
                            Equal(bus.ReadDoubleWord(gatedStatus) & lineLowTimeout, 0, "The replacement waits 512 functional clocks after reopening the gate");
                            Expect(!gatedDevice.MasterIRQ.IsSet, "The replacement timeout IRQ is still pending one ns early");
                            RunForNanoseconds(1);
                        }
                        Equal(bus.ReadDoubleWord(gatedStatus) & lineLowTimeout, lineLowTimeout, "The completed timeout sets TOIF");
                        Expect(gatedDevice.MasterIRQ.IsSet, "The enabled timeout raises the IRQ");
                    }
                    finally
                    {
                        controller.MasterIRQ.RemoveStateChangedHook(OnControllerTimeout);
                        peer.MasterIRQ.RemoveStateChangedHook(OnPeerTimeout);
                        controller.SetExternalBusLines(clockLow: false, dataLow: false);
                        peer.SetExternalBusLines(clockLow: false, dataLow: false);
                        bus.WriteDoubleWord(ClockControl, sircDividedByTwelve | 2);
                        bus.WriteDoubleWord(peerClock, sircDividedByTwelve | 2);
                    }

                    void OnControllerTimeout(bool asserted) => GateOther(asserted, peerBase, peerClock, peer);
                    void OnPeerTimeout(bool asserted) => GateOther(asserted, Base, ClockControl, controller);

                    void GateOther(bool asserted, uint otherBase, uint otherClock, YuntuI2C other)
                    {
                        if(!asserted || gated.HasValue)
                        {
                            return;
                        }
                        gated = (otherBase, otherClock, other);
                        if(replaceTimeout)
                        {
                            bus.WriteDoubleWord(otherBase + (Timeout - Base), 2);
                        }
                        bus.WriteDoubleWord(otherClock, sircDividedByTwelve & ~1u);
                    }
                }

                void SetUp(uint controllerBase, uint clock)
                {
                    bus.WriteDoubleWord(clock, sircDividedByTwelve | 2);
                    bus.WriteDoubleWord(clock, sircDividedByTwelve);
                    bus.WriteDoubleWord(controllerBase + (Timeout - Base), 1);
                    bus.WriteDoubleWord(controllerBase + (Interrupts - Base), lineLowTimeout);
                    bus.WriteDoubleWord(controllerBase, 1);
                }
            }

            public void CheckExternalPadRoutes(IMachine machine)
            {
                const uint sirc = 0x201, lineLowTimeout = 1u << 8, watchSda = 1u << 15;
                var routes = new (int Controller, char Port, uint Mux, int SCL, int SDA, uint Function)[]
                {
                    (0, 'b', 0x40013000, 7, 6, 2),
                    (1, 'd', 0x40015000, 3, 2, 4),
                    (2, 'a', 0x40012000, 7, 6, 5),
                    (2, 'e', 0x40016000, 8, 9, 4),
                };
                foreach(var (index, port, mux, clockPin, dataPin, function) in routes)
                {
                    var gpio = (YuntuGPIO)machine[$"sysbus.gpio{port}"];
                    var i2c = (YuntuI2C)machine[$"sysbus.i2c{index}"];
                    var ipc = ClockControl + (uint)index * 4;
                    var address = Base + (uint)index * 0x1000;
                    bus.WriteDoubleWord(ipc, sirc | 2);
                    bus.WriteDoubleWord(ipc, sirc);
                    bus.WriteDoubleWord(address + 0x10, lineLowTimeout);
                    bus.WriteDoubleWord(address + 0x24, watchSda | 3);
                    bus.WriteDoubleWord(address, 1);
                    foreach(var pin in new[] { clockPin, dataPin })
                    {
                        var control = mux + (uint)pin * 4;
                        gpio.OnGPIO(pin, false);
                        RunFor(64);
                        Expect(!i2c.MasterIRQ.IsSet, $"P{port}{pin} is disconnected before selecting I2C{index}");
                        bus.WriteDoubleWord(control, function << 8);
                        RunFor(64);
                        Expect(i2c.MasterIRQ.IsSet, $"P{port}{pin} reaches I2C{index} through its alternate function");
                        bus.WriteDoubleWord(control, 0);
                        Expect(!i2c.MasterIRQ.IsSet, $"Disconnecting P{port}{pin} releases I2C{index}");
                    }
                }
            }

            public void CheckMasterPinTransfer(YuntuGPIO portA)
            {
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunctionWithPullUp = (5u << 8) | 3;
                const uint gpioInput = 0x40011010, sdaHigh = 1u << 6, sclHigh = 1u << 7, bothHigh = sdaHigh | sclHigh;
                const uint transferFlags = BusBusy | Nack | StopFlag | OperationError;
                const uint start = 0x1a0, payload = 0x96, stop = 0x200;

                uint Lines() => bus.ReadDoubleWord(gpioInput) & bothHigh;
                uint PendingCommands() => (bus.ReadDoubleWord(i2c + 0x14) >> 8) & 7;

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(ipc, sircDividedBySix);
                portA.ReleaseExternalInput(6);
                portA.ReleaseExternalInput(7);
                bus.WriteDoubleWord(sdaMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(sclMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(i2c + 4, 0x03040102);
                bus.WriteDoubleWord(i2c + 8, 1); // Divide the 2 MHz functional clock by two.
                bus.WriteDoubleWord(i2c, 1);
                Equal(Lines(), bothHigh, "The selected I2C2 pads idle high");

                bus.WriteDoubleWord(i2c + 0x1c, start);
                bus.WriteDoubleWord(i2c + 0x1c, payload);
                bus.WriteDoubleWord(i2c + 0x1c, stop);
                Equal(Lines(), sclHigh, "START pulls SDA low while SCL stays high");
                RunForNanoseconds(2999);
                Equal(Lines(), sclHigh, "The START holds SCL high until the 3 µs deadline");
                RunForNanoseconds(1);
                Equal(Lines(), 0, "SCL falls at 3 µs");
                RunFor(1);
                bus.WriteDoubleWord(ipc, sircDividedBySix & ~1u);
                RunFor(20);
                Equal(Lines(), 0, "Clock gating holds both pins in the unfinished SDA hold phase");
                bus.WriteDoubleWord(ipc, sircDividedBySix);
                RunForNanoseconds(999);
                Equal(Lines(), 0, "The SDA hold phase retains its remaining clock cycles");
                RunForNanoseconds(1);
                Equal(Lines(), sdaHigh, "SDA carries the first address bit at 5 µs");
                RunFor(3);
                Equal(Lines(), bothHigh, "The first address clock rises at 8 µs");
                RunFor(5);
                Equal(Lines(), sdaHigh, "The next clock falls at 13 µs");

                RunFor(73);
                Equal(Lines(), sdaHigh, "The controller releases SDA for the address ACK");
                portA.OnGPIO(6, false);
                RunFor(2);
                Equal(Lines(), sclHigh, "The ninth address clock rises at 88 µs with SDA held low");
                RunFor(5);
                Equal(PendingCommands(), 2, "The external ACK completes the address at 93 µs");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & Nack, 0, "The address ACK prevents NACKIF");
                portA.ReleaseExternalInput(6);

                uint receivedPayload = 0;
                for(var bit = 0; bit < 8; bit++)
                {
                    RunFor(bit == 0 ? 5UL : 10UL);
                    var lines = Lines();
                    Equal(lines & sclHigh, sclHigh, "The payload bit is sampled on a rising SCL edge");
                    receivedPayload = (receivedPayload << 1) | ((lines & sdaHigh) != 0 ? 1u : 0);
                }
                Equal(receivedPayload, payload, "The master produces the payload MSB-first on SDA");
                RunFor(8);
                Equal(Lines(), sdaHigh, "The controller releases SDA for the payload ACK");
                portA.OnGPIO(6, false);
                RunFor(2);
                Equal(Lines(), sclHigh, "The ninth payload clock rises at 178 µs with SDA held low");
                RunFor(5);
                Equal(PendingCommands(), 1, "The external ACK completes the payload at 183 µs");
                portA.ReleaseExternalInput(6);
                RunFor(5);
                Equal(Lines(), sclHigh, "STOP raises SCL at 188 µs while SDA stays low");
                RunForNanoseconds(3999);
                Equal(Lines(), sclHigh, "SDA stays low until the programmed STOP setup time elapses");
                RunForNanoseconds(1);
                Equal(Lines(), bothHigh, "STOP releases SDA at 192 µs");
                Equal(PendingCommands(), 0, "The acknowledged write drains the TX FIFO");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, StopFlag, "The acknowledged write ends with STOPIF");

                bus.WriteDoubleWord(i2c + 0x0c, StopFlag);
                bus.WriteDoubleWord(i2c + 0x1c, start);
                RunForNanoseconds(4999);
                Equal(Lines(), bothHigh, "The bus stays free for the minimum SCL low period after STOP");
                RunForNanoseconds(1);
                Equal(Lines(), sclHigh, "The queued START starts when the minimum bus-free interval ends");
                RunFor(93);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, BusBusy | Nack, "An unacknowledged address raises NACKIF");
                RunFor(9);
                Equal(Lines(), bothHigh, "Automatic STOP releases both pads after NACK");
                Equal(PendingCommands(), 0, "The unacknowledged address completes its TX FIFO entry");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, Nack | StopFlag, "NACKIF and STOPIF remain visible after automatic STOP");

                bus.WriteDoubleWord(i2c + 0x0c, Nack | StopFlag);
                bus.WriteDoubleWord(i2c + 0x1c, start);
                bus.WriteDoubleWord(i2c + 0x1c, start | 1);
                bus.WriteDoubleWord(i2c + 0x1c, 0x400);
                bus.WriteDoubleWord(i2c + 0x1c, stop);
                RunFor(5 + 86);
                portA.OnGPIO(6, false);
                portA.OnGPIO(7, false);
                RunFor(20);
                Equal(PendingCommands(), 4, "The target stretches the address ACK after the master releases SCL");
                Equal(Lines(), 0, "The external target holds SCL low during stretching");
                portA.ReleaseExternalInput(7);
                Equal(Lines(), sclHigh, "Releasing the stretch allows SCL to rise immediately");
                RunFor(5);
                Equal(PendingCommands(), 3, "The full high interval completes the stretched ACK");
                portA.ReleaseExternalInput(6);
                RunFor(5);
                Equal(Lines(), bothHigh, "Repeated START releases both pins for its setup interval");
                RunFor(4);
                Equal(Lines(), sclHigh, "Repeated START pulls SDA low after SCL has been high for setup");
                RunFor(86);
                portA.OnGPIO(6, false);
                RunFor(7);
                const uint readPayload = 0x69;
                for(var bit = 7; bit >= 0; bit--)
                {
                    if((readPayload & (1u << bit)) != 0)
                    {
                        portA.ReleaseExternalInput(6);
                    }
                    else
                    {
                        portA.OnGPIO(6, false);
                    }
                    RunFor(10);
                }
                portA.ReleaseExternalInput(6);
                RunFor(5);
                Equal(Lines(), bothHigh, "The master releases SDA to NACK the last received byte");
                RunFor(5);
                Equal(bus.ReadDoubleWord(i2c + 0x1c), readPayload, "The master assembles the external SDA samples in RXFIFO");
                RunFor(9);
                Equal(Lines(), bothHigh, "The combined read ends with both pins released");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, StopFlag, "The ACKed combined read raises STOPIF");

                bus.WriteDoubleWord(i2c + 0x0c, StopFlag);
                bus.WriteDoubleWord(i2c + 0x1c, start);
                RunFor(2);
                Equal(Lines(), bothHigh, "The queued START waits after STOP before an external pulse");
                portA.OnGPIO(7, false);
                RunFor(1);
                Equal(Lines(), sdaHigh, "External SCL low interrupts bus-free qualification");
                portA.ReleaseExternalInput(7);
                Equal(Lines(), bothHigh, "Releasing SCL begins a new bus-free interval");
                RunForNanoseconds(4999);
                Equal(Lines(), bothHigh, "The restarted bus-free interval has one nanosecond left");
                RunForNanoseconds(1);
                Equal(Lines(), sclHigh, "The queued START pulls SDA low after five uninterrupted microseconds");

                const uint arbitrationLost = 1u << 7, masterActive = 1u << 17;
                var arbitrationStatus = transferFlags | arbitrationLost | masterActive;
                bus.WriteDoubleWord(i2c + 0x10, arbitrationLost);
                RunFor(86);
                portA.OnGPIO(6, false);
                RunFor(3);
                Equal(Lines(), sclHigh, "The external target holds SDA low in the high interval of the address ACK");
                portA.ReleaseExternalInput(6);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, arbitrationLost,
                    "An external STOP in the ACK slot ends the local transfer with ARBIF");
                Equal(PendingCommands(), 1, "The interrupted address remains in the TX FIFO");

                bus.WriteDoubleWord(i2c + 0x14, 1u << 15);
                bus.WriteDoubleWord(i2c + 0x0c, arbitrationLost);
                bus.WriteDoubleWord(i2c + 0x1c, start | 1);
                bus.WriteDoubleWord(i2c + 0x1c, 0x400);
                bus.WriteDoubleWord(i2c + 0x1c, stop);
                RunFor(86);
                portA.OnGPIO(6, false);
                RunFor(7);
                portA.ReleaseExternalInput(6);
                RunFor(5);
                Equal(Lines(), bothHigh, "The target sends a high first read bit");
                portA.OnGPIO(6, false);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, BusBusy | arbitrationLost,
                    "An external START in the first read bit ends the local transfer while the external bus stays busy");
                Equal(bus.ReadDoubleWord(i2c + 0x1c), 1u << 16, "The aborted read does not publish a partial byte");
                portA.ReleaseExternalInput(6);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, arbitrationLost,
                    "The external STOP clears BUSY without reporting a locally generated STOP");

                HoldSdaAfterAcknowledging(stop);
                RunFor(8);
                Equal(Lines(), sclHigh, "SDA stays low during the STOP setup interval");
                RunFor(1);
                Equal(Lines(), sclHigh, "The external drive prevents the SDA edge for the local STOP");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, BusBusy | arbitrationLost,
                    "Releasing SDA during STOP loses arbitration when the pin stays low");
                portA.ReleaseExternalInput(6);
                Equal(Lines(), bothHigh, "The external STOP releases the bus");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, arbitrationLost,
                    "The later external STOP clears BUSY without setting local STOPIF");

                HoldSdaAfterAcknowledging(start | 1);
                RunFor(8);
                Equal(Lines(), sclHigh, "The external drive holds SDA low during repeated START setup");
                RunFor(1);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, BusBusy | arbitrationLost,
                    "The master loses arbitration when SDA never rises before repeated START");
                RunFor(10);
                Equal(Lines(), sclHigh, "The master refrains from clocking the next address after the blocked repeated START");
                Equal(PendingCommands(), 1, "The blocked repeated START remains queued");
                portA.ReleaseExternalInput(6);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & arbitrationStatus, arbitrationLost,
                    "The external STOP releases the bus after the blocked repeated START");

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(sdaMux, 0);
                bus.WriteDoubleWord(sclMux, 0);

                void HoldSdaAfterAcknowledging(uint nextCommand)
                {
                    bus.WriteDoubleWord(i2c + 0x14, 1u << 15);
                    bus.WriteDoubleWord(i2c + 0x0c, arbitrationLost);
                    bus.WriteDoubleWord(i2c + 0x1c, start);
                    bus.WriteDoubleWord(i2c + 0x1c, nextCommand);
                    RunFor(86);
                    portA.OnGPIO(6, false);
                    RunFor(7);
                    Equal(PendingCommands(), 1, "The target acknowledges the address and holds SDA low into the next command");
                }
            }

            public void CheckMasterPinClockSynchronization(YuntuGPIO portA)
            {
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunctionWithPullUp = (5u << 8) | 3;
                const uint gpioInput = 0x40011010, sdaHigh = 1u << 6, sclHigh = 1u << 7, bothHigh = sdaHigh | sclHigh;
                const uint arbitrationLost = 1u << 7;

                uint Lines() => bus.ReadDoubleWord(gpioInput) & bothHigh;

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(ipc, sircDividedBySix);
                portA.ReleaseExternalInput(6);
                portA.ReleaseExternalInput(7);
                bus.WriteDoubleWord(sdaMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(sclMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(i2c + 4, 0x03040102);
                bus.WriteDoubleWord(i2c + 8, 1); // 1 MHz divided clock, 5 µs low and 5 µs high.
                bus.WriteDoubleWord(i2c, 1);
                bus.WriteDoubleWord(i2c + 0x1c, 0x1a0);
                bus.WriteDoubleWord(i2c + 0x1c, 0x200);

                RunFor(8);
                Equal(Lines(), bothHigh, "The first address bit has a high clock and data value");
                RunFor(2);
                portA.OnGPIO(7, false);
                RunFor(2);
                portA.ReleaseExternalInput(7);
                Equal(Lines(), 0, "The competing falling edge starts the local low interval and the next data bit");
                RunForNanoseconds(2999);
                Equal(Lines(), 0, "The local controller keeps SCL low for its full programmed interval");
                RunForNanoseconds(1);
                Equal(Lines(), sclHigh, "The next clock rises five microseconds after the competing falling edge");

                RunFor(2);
                portA.OnGPIO(7, false);
                RunFor(7);
                Equal(Lines(), sdaHigh, "The external controller extends the next low interval after the local controller releases SCL");
                portA.ReleaseExternalInput(7);
                Equal(Lines(), bothHigh, "The third address bit rises when the longer low interval ends");
                RunForNanoseconds(4999);
                Equal(Lines(), bothHigh, "The full high interval starts at the shared rising edge");
                RunForNanoseconds(1);
                Equal(Lines(), sdaHigh, "The next falling edge follows the synchronized clock");

                RunFor(53);
                Equal(Lines(), sdaHigh, "The synchronized transfer releases SDA for the address ACK");
                portA.OnGPIO(6, false);
                RunFor(7);
                portA.ReleaseExternalInput(6);
                RunFor(9);
                Equal(Lines(), bothHigh, "STOP releases the synchronized bus");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & (BusBusy | arbitrationLost | Nack | StopFlag), StopFlag,
                    "The synchronized transfer acknowledges the address and ends without arbitration loss");

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(sdaMux, 0);
                bus.WriteDoubleWord(sclMux, 0);
            }

            public void CheckWiredControllers(IMachine machine, YuntuGPIO portA, bool eepromRead = false)
            {
                const uint masterBase = 0x40025000, slaveBase = 0x40024000, sircDividedBySix = 0x50201;
                const uint masterClock = ClockControl + 8, slaveClock = ClockControl + 4;
                const uint masterStatus = masterBase + 0x0c, masterInterrupts = masterBase + 0x10, masterData = masterBase + 0x1c;
                const uint slaveControl = slaveBase + 0x100, slaveStatus = slaveBase + 0x10c, slaveInterrupts = slaveBase + 0x110;
                const uint slaveData = slaveBase + 0x114, slaveAddress = slaveBase + 0x11c, receivedAddress = slaveBase + 0x120;
                const uint masterSdaMux = 0x40012018, masterSclMux = 0x4001201c, masterFunctionWithPullUp = (5u << 8) | 3;
                const uint slaveSdaMux = 0x40015008, slaveSclMux = 0x4001500c, slaveFunctionWithPullUp = (4u << 8) | 3;
                const int masterSda = 6, masterScl = 7, slaveSda = 2, slaveScl = 3;
                const uint masterGpioInput = 0x40011010, slaveGpioInput = 0x40011310;
                const uint address = 0xa0, payload = 0x96, addressValid = 1u << 3, addressStall = 1u << 4;
                const uint arbitrationLost = 1u << 7, targetOperationError = 1u << 13;
                const uint masterFlags = BusBusy | StopFlag | Nack | arbitrationLost | OperationError;
                const uint slaveFlags = addressValid | RxReady | StopFlag | arbitrationLost | targetOperationError;
                var master = (YuntuI2C)machine["sysbus.i2c2"];
                var portD = (YuntuGPIO)machine["sysbus.gpiod"];

                uint PendingCommands() => (bus.ReadDoubleWord(masterBase + 0x14) >> 8) & 7;

                void CheckLines(bool sclHigh, bool sdaHigh, string message)
                {
                    var masterMask = (1u << masterScl) | (1u << masterSda);
                    var slaveMask = (1u << slaveScl) | (1u << slaveSda);
                    var masterLevels = (sclHigh ? 1u << masterScl : 0) | (sdaHigh ? 1u << masterSda : 0);
                    var slaveLevels = (sclHigh ? 1u << slaveScl : 0) | (sdaHigh ? 1u << slaveSda : 0);
                    Equal(bus.ReadDoubleWord(masterGpioInput) & masterMask, masterLevels, $"{message} at I2C2");
                    Equal(bus.ReadDoubleWord(slaveGpioInput) & slaveMask, slaveLevels, $"{message} at I2C1");
                }

                void DriveOpenDrain(YuntuGPIO port, int pin, bool low)
                {
                    if(low == port.HasExternalLevel(pin))
                    {
                        return;
                    }
                    if(low)
                    {
                        port.OnGPIO(pin, false);
                    }
                    else
                    {
                        port.ReleaseExternalInput(pin);
                    }
                }

                void ForwardDrive(YuntuGPIO port, int scl, int sda, bool clockLow, bool dataLow)
                {
                    if(clockLow)
                    {
                        DriveOpenDrain(port, scl, true);
                    }
                    DriveOpenDrain(port, sda, dataLow);
                    if(!clockLow)
                    {
                        DriveOpenDrain(port, scl, false);
                    }
                }

                void ForwardMasterDrive() => ForwardDrive(portD, slaveScl, slaveSda,
                    master.MasterPadClockDrive == false, master.MasterPadDataDrive == false);
                void ForwardSlaveDrive() => ForwardDrive(portA, masterScl, masterSda, peer.TargetPadClockLow, peer.TargetPadDataLow);

                Expect(master.TargetPeer == null, "The wired master communicates through its pads");
                bus.WriteDoubleWord(masterClock, sircDividedBySix | 2);
                bus.WriteDoubleWord(masterClock, sircDividedBySix);
                bus.WriteDoubleWord(slaveClock, sircDividedBySix | 2);
                bus.WriteDoubleWord(slaveClock, sircDividedBySix);
                portA.ReleaseExternalInput(masterSda);
                portA.ReleaseExternalInput(masterScl);
                portD.ReleaseExternalInput(slaveSda);
                portD.ReleaseExternalInput(slaveScl);
                bus.WriteDoubleWord(masterSdaMux, masterFunctionWithPullUp);
                bus.WriteDoubleWord(masterSclMux, masterFunctionWithPullUp);
                bus.WriteDoubleWord(slaveSdaMux, slaveFunctionWithPullUp);
                bus.WriteDoubleWord(slaveSclMux, slaveFunctionWithPullUp);
                bus.WriteDoubleWord(masterBase + 4, 0x03040102);
                bus.WriteDoubleWord(masterBase + 8, 1); // 100 kbit/s from the divided 2 MHz functional clock.
                bus.WriteDoubleWord(masterInterrupts, StopFlag);
                bus.WriteDoubleWord(slaveAddress, address);
                bus.WriteDoubleWord(slaveInterrupts, addressValid | RxReady | StopFlag);
                bus.WriteDoubleWord(slaveControl, 1 | addressStall);
                bus.WriteDoubleWord(masterBase, 1);

                master.MasterPadDriveChanged += ForwardMasterDrive;
                peer.TargetPadDriveChanged += ForwardSlaveDrive;
                try
                {
                    CheckLines(true, true, "Both pull-ups provide an idle bus");
                    if(eepromRead)
                    {
                        CheckEEPROMRead();
                        return;
                    }
                    bus.WriteDoubleWord(masterData, 0x100 | address);
                    bus.WriteDoubleWord(masterData, payload);
                    bus.WriteDoubleWord(masterData, 0x200);
                    RunFor(108); // The target holds the ninth clock low for 20 µs past its nominal rise.
                    CheckLines(false, false, "The target holds SCL low with its address ACK ready");
                    Expect(master.MasterPadClockDrive == null && peer.TargetPadClockLow, "Only the target is stretching the address clock");
                    Equal(PendingCommands(), 3, "All master commands remain queued during ADRSTALL");
                    Equal(bus.ReadDoubleWord(slaveStatus) & slaveFlags, addressValid, "The wired target reports the matched address");
                    Expect(peer.SlaveIRQ.IsSet, "ADDRIE signals the matched address");

                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address, "Firmware consumes the address from SRADDR");
                    CheckLines(true, false, "Reading SRADDR releases SCL with SDA still acknowledging");
                    Expect(!peer.SlaveIRQ.IsSet, "Consuming the address clears the address IRQ");
                    RunForNanoseconds(4999);
                    Equal(PendingCommands(), 3, "The stretched ninth high interval has one nanosecond left");
                    RunForNanoseconds(1);
                    Equal(PendingCommands(), 2, "The master completes the address after the full ninth high interval");
                    Equal(bus.ReadDoubleWord(masterStatus) & masterFlags, BusBusy, "The master accepts the target's physical address ACK");

                    RunFor(85);
                    CheckLines(true, false, "The target acknowledges the payload on the ninth clock");
                    Equal(bus.ReadDoubleWord(slaveStatus) & slaveFlags, RxReady, "The wired target reports the received byte");
                    Expect(peer.SlaveIRQ.IsSet, "RXIE signals the received byte");
                    Equal(bus.ReadDoubleWord(slaveData), payload, "The target receives the transmitted byte through SDA");
                    Expect(!peer.SlaveIRQ.IsSet, "Reading SDATA clears the receive IRQ");
                    RunFor(5);
                    Equal(PendingCommands(), 1, "The payload ACK leaves only STOP queued");

                    RunFor(8);
                    CheckLines(true, false, "SDA stays low during STOP setup");
                    Expect(!master.MasterIRQ.IsSet && !peer.SlaveIRQ.IsSet, "Both STOP IRQs wait for the physical bus edge");
                    RunFor(1);
                    CheckLines(true, true, "STOP releases both open-drain lines");
                    Equal(PendingCommands(), 0, "The completed bus transaction drains the master FIFO");
                    Equal(bus.ReadDoubleWord(masterStatus) & masterFlags, StopFlag, "The master reports a successful STOP");
                    Equal(bus.ReadDoubleWord(slaveStatus) & slaveFlags, StopFlag, "The target detects STOP from the wired SDA edge");
                    Expect(master.MasterIRQ.IsSet && peer.SlaveIRQ.IsSet, "Both controllers signal their enabled STOP IRQs");

                    CheckTenBitRead();
                }
                finally
                {
                    master.MasterPadDriveChanged -= ForwardMasterDrive;
                    peer.TargetPadDriveChanged -= ForwardSlaveDrive;
                    bus.WriteDoubleWord(masterClock, sircDividedBySix | 2);
                    bus.WriteDoubleWord(slaveClock, sircDividedBySix | 2);
                    bus.WriteDoubleWord(masterSdaMux, 0);
                    bus.WriteDoubleWord(masterSclMux, 0);
                    bus.WriteDoubleWord(slaveSdaMux, 0);
                    bus.WriteDoubleWord(slaveSclMux, 0);
                    portA.ReleaseExternalInput(masterSda);
                    portA.ReleaseExternalInput(masterScl);
                    portD.ReleaseExternalInput(slaveSda);
                    portD.ReleaseExternalInput(slaveScl);
                }

                void CheckEEPROMRead()
                {
                    const uint repeatedStart = 1u << 5, pointer = 0x27, reply = 0x6d;
                    const uint startWrite = 0x100 | address, startRead = startWrite | 1;
                    // An EEPROM in its internal write cycle leaves the address ACK undriven.
                    bus.WriteDoubleWord(slaveControl, 0);
                    bus.WriteDoubleWord(masterInterrupts, Nack | StopFlag);
                    bus.WriteDoubleWord(masterData, startWrite);
                    bus.WriteDoubleWord(masterData, startWrite);
                    RunFor(120);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterFlags, Nack | StopFlag,
                        "The busy device NACKs the address and the controller sends STOP");
                    Equal(PendingCommands(), 1, "The next poll stays queued until NACKIF is cleared");
                    CheckLines(true, true, "The first poll releases both lines");
                    Expect(master.MasterIRQ.IsSet, "NACK and STOP assert the enabled master IRQ");

                    bus.WriteDoubleWord(slaveControl, 1 | addressStall);
                    bus.WriteDoubleWord(masterData, pointer);
                    bus.WriteDoubleWord(masterData, startRead);
                    bus.WriteDoubleWord(masterData, 0x400);
                    bus.WriteDoubleWord(masterStatus, Nack | StopFlag);
                    Expect(!master.MasterIRQ.IsSet, "Acknowledging NACK and STOP clears the IRQ as the retry starts");
                    RunFor(108);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address, "The ready device recognizes the retry address");
                    RunFor(90); // Finish the address ACK, then clock the pointer and begin its ACK.
                    Equal(bus.ReadDoubleWord(slaveData), pointer, "The retry delivers the EEPROM word address");
                    bus.WriteDoubleWord(masterData, 0x200);

                    RunFor(122); // Finish the pointer ACK and allow the repeated read address to stretch SCL.
                    Equal(bus.ReadDoubleWord(slaveStatus) & (slaveFlags | repeatedStart), addressValid | repeatedStart,
                        "The EEPROM read address follows a repeated START without an intervening STOP");
                    bus.WriteDoubleWord(slaveData, reply);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address | 1, "The target receives the same address with R/W set");
                    RunFor(95);
                    Equal(bus.ReadDoubleWord(masterData), reply, "The controller reads the byte selected by the word address");
                    RunFor(9);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterFlags, StopFlag, "The successful read ends with STOP and no errors");
                    Equal(bus.ReadDoubleWord(slaveStatus) & slaveFlags, StopFlag, "The target sees STOP after the single-byte read");
                    CheckLines(true, true, "The EEPROM read returns the bus to idle");
                }

                void CheckTenBitRead()
                {
                    const uint tenBitAddress = 0x253, tenBitMode = 1u << 16, reply = 0x69;
                    const uint repeatedStart = 1u << 5;
                    const uint writeHeader = 0xf0 | ((tenBitAddress >> 7) & 6), readHeader = writeHeader | 1;
                    bus.WriteDoubleWord(masterStatus, StopFlag);
                    bus.WriteDoubleWord(slaveStatus, StopFlag);
                    bus.WriteDoubleWord(slaveAddress, tenBitAddress << 1);
                    bus.WriteDoubleWord(slaveControl, 1 | addressStall | tenBitMode);
                    bus.WriteDoubleWord(masterData, 0x100 | writeHeader);
                    bus.WriteDoubleWord(masterData, tenBitAddress & 0xff);
                    bus.WriteDoubleWord(masterData, 0x100 | readHeader);
                    bus.WriteDoubleWord(masterData, 0x400);

                    RunFor(5 + 93);
                    Equal(PendingCommands(), 3, "The physical target acknowledges the ten-bit write prefix");
                    Expect(!peer.SlaveIRQ.IsSet, "The prefix alone does not publish a complete address");
                    bus.WriteDoubleWord(masterData, 0x200);
                    RunFor(105);
                    CheckLines(false, false, "The complete ten-bit write address holds the ACK clock until SRADDR is read");
                    Equal(PendingCommands(), 4, "The remaining commands wait for the target to consume the write address");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | (tenBitAddress << 1), "SRADDR reports all ten write address bits");

                    RunFor(5 + 97 + 20);
                    CheckLines(false, false, "The repeated ten-bit read header also stretches its physical ACK clock");
                    Equal(bus.ReadDoubleWord(slaveStatus) & (slaveFlags | repeatedStart), addressValid | repeatedStart,
                        "The target recognizes the repeated START and matches the remembered address for read");
                    bus.WriteDoubleWord(slaveData, reply);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8001 | (tenBitAddress << 1), "SRADDR reports the ten-bit address with the read direction");
                    RunFor(5 + 90);
                    Equal(bus.ReadDoubleWord(masterData), reply, "The physical master reads the byte transmitted by the ten-bit target");
                    RunFor(9);
                    CheckLines(true, true, "The wired ten-bit read ends with both lines released");
                    Equal(bus.ReadDoubleWord(masterStatus) & masterFlags, StopFlag, "The ten-bit read completes without a NACK or error");
                    Equal(bus.ReadDoubleWord(slaveStatus) & slaveFlags, StopFlag, "The ten-bit target detects the terminating STOP");

                    bus.WriteDoubleWord(masterStatus, StopFlag);
                    bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag);
                    bus.WriteDoubleWord(masterData, 0x100 | readHeader);
                    RunFor(5 + 93 + 9);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterFlags, Nack | StopFlag, "A fresh ten-bit read header is NACKed after STOP");
                    Equal(bus.ReadDoubleWord(slaveStatus) & slaveFlags, 0, "The unmatched header does not address the target again");
                }
            }

            public void CheckHighSpeedPinTransfer(YuntuGPIO portA)
            {
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunctionWithPullUp = (5u << 8) | 3;
                const int sda = 6, scl = 7;
                const uint gpioInput = 0x40011010, sdaHigh = 1u << sda, sclHigh = 1u << scl, bothHigh = sdaHigh | sclHigh;
                const uint controllerCode = 0x09, address = 0xa0, payload = 0x96;
                const ulong qualificationNanoseconds = 11;
                const uint arbitrationLost = 1u << 7, timeoutFlag = 1u << 8, monitorSda = 1u << 15;
                const uint transferFlags = BusBusy | StopFlag | Nack | arbitrationLost | timeoutFlag | OperationError;

                uint Lines() => bus.ReadDoubleWord(gpioInput) & bothHigh;
                uint PendingCommands() => (bus.ReadDoubleWord(i2c + 0x14) >> 8) & 7;
                uint TransferStatus() => bus.ReadDoubleWord(i2c + 0x0c) & transferFlags;

                uint ReadClockedBits(int count, ulong period)
                {
                    uint value = 0;
                    for(var bit = 0; bit < count; bit++)
                    {
                        if(bit != 0)
                        {
                            RunFor(period);
                        }
                        var lines = Lines();
                        Equal(lines & sclHigh, sclHigh, "SCL is high when sampling SDA");
                        value = (value << 1) | ((lines & sdaHigh) != 0 ? 1u : 0);
                    }
                    return value;
                }

                void ConfigurePins()
                {
                    bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                    bus.WriteDoubleWord(ipc, sircDividedBySix);
                    portA.ReleaseExternalInput(sda);
                    portA.ReleaseExternalInput(scl);
                    bus.WriteDoubleWord(sdaMux, i2cFunctionWithPullUp);
                    bus.WriteDoubleWord(sclMux, i2cFunctionWithPullUp);
                    bus.WriteDoubleWord(i2c + 4, 0x03040102);   // 10 µs per bit and 3 µs START hold.
                    bus.WriteDoubleWord(i2c + 8, 1);            // Divide the 2 MHz functional clock by two.
                    bus.WriteDoubleWord(i2c + 0x28, 0x01030002); // 6 µs per Hs bit (4 µs low, 2 µs high).
                    bus.WriteDoubleWord(i2c, 1);
                }

                void CheckAddressNack(bool injectSdaSpike)
                {
                    ConfigurePins();
                    bus.WriteDoubleWord(i2c + 0x1c, 0x300 | controllerCode);
                    bus.WriteDoubleWord(i2c + 0x1c, 0x900 | address);

                    // A 10 ns spike straddles the Hs address ACK sample at 158 µs.
                    RunForNanoseconds(157_996);
                    Equal(Lines(), bothHigh, "The Hs address has no responding target on the ninth clock");
                    if(injectSdaSpike)
                    {
                        portA.OnGPIO(sda, false);
                        Equal(Lines(), sclHigh, "The external spike reaches the SDA pad");
                    }
                    RunForNanoseconds(10);
                    if(injectSdaSpike)
                    {
                        portA.ReleaseExternalInput(sda);
                    }

                    Equal(TransferStatus(), BusBusy | Nack, injectSdaSpike
                        ? "A 10 ns SDA spike does not acknowledge the Hs address"
                        : "An unanswered Hs address sets NACKIF before the automatic STOP");
                    RunFor(7);
                    Equal(TransferStatus(), StopFlag | Nack, "The unanswered Hs address ends with an automatic STOP");
                }

                void CheckStopWithLateSdaHold()
                {
                    ConfigurePins();
                    bus.WriteDoubleWord(i2c + 0x1c, 0x300 | controllerCode);
                    bus.WriteDoubleWord(i2c + 0x1c, 0x900 | address);
                    bus.WriteDoubleWord(i2c + 0x1c, 0x200);
                    RunFor(153);
                    portA.OnGPIO(sda, false);
                    RunFor(7);
                    portA.ReleaseExternalInput(sda);

                    // The master already holds SDA low. The external drive starts four ns before STOP.
                    RunForNanoseconds(4996);
                    Equal(Lines(), sclHigh, "The Hs STOP setup holds SDA low with SCL high");
                    portA.OnGPIO(sda, false);
                    RunForNanoseconds(4);
                    Equal(Lines(), sclHigh, "The late external hold keeps SDA low at the end of the STOP setup");
                    Equal(TransferStatus(), BusBusy, "Hs STOPIF waits when the physical SDA line never rose");
                    Equal(PendingCommands(), 1, "The Hs STOP stays queued while the late external hold qualifies");
                    RunForNanoseconds(qualificationNanoseconds);
                    Equal(TransferStatus(), BusBusy, "The qualified late hold still prevents Hs STOP");

                    portA.ReleaseExternalInput(sda);
                    Equal(Lines(), bothHigh, "Releasing the late hold creates a physical Hs STOP");
                    RunForNanoseconds(qualificationNanoseconds - 1);
                    Equal(TransferStatus(), BusBusy, "The Hs STOP waits for the SDA rise to qualify");
                    RunForNanoseconds(1);
                    Equal(TransferStatus(), StopFlag, "The qualified SDA rise signals Hs STOPIF");
                    Equal(PendingCommands(), 0, "The qualified Hs STOP retires the queued command");
                }

                ConfigurePins();
                bus.WriteDoubleWord(i2c + 0x1c, 0x300 | controllerCode);
                bus.WriteDoubleWord(i2c + 0x1c, 0x900 | address);
                bus.WriteDoubleWord(i2c + 0x1c, payload);
                bus.WriteDoubleWord(i2c + 0x1c, 0x200);

                Equal(Lines(), sclHigh, "The Hs controller code starts with the normal START waveform");
                RunFor(8);
                Equal(ReadClockedBits(8, 10), controllerCode, "The controller code is sent at the normal bit rate");
                RunFor(10);
                Equal(Lines(), bothHigh, "The ninth normal clock transmits the expected NACK");
                RunForNanoseconds(4999);
                Equal(PendingCommands(), 4, "The normal ninth clock has one nanosecond left");
                RunForNanoseconds(1);
                Equal(PendingCommands(), 3, "The controller code completes at 93 µs");
                Equal(TransferStatus(), BusBusy, "The controller-code NACK keeps the transfer active");

                RunForNanoseconds(4999);
                Equal(Lines(), sdaHigh, "SCL stays low for the last normal-mode low interval");
                RunForNanoseconds(1);
                Equal(Lines(), bothHigh, "SCL rises for repeated START after the normal-mode low period");
                RunForNanoseconds(2999);
                Equal(Lines(), bothHigh, "SDA stays high for the Hs repeated START setup interval");
                RunForNanoseconds(1);
                Equal(Lines(), sclHigh, "Repeated START pulls SDA low at 101 µs");
                RunForNanoseconds(6999);
                Equal(Lines(), sdaHigh, "The first Hs address bit is set up while SCL remains low");
                portA.OnGPIO(scl, false);
                RunForNanoseconds(1);
                RunFor(3);
                Equal(Lines(), sdaHigh, "The target can stretch SCL before the first address clock after repeated START");
                portA.ReleaseExternalInput(scl);
                RunForNanoseconds(qualificationNanoseconds);
                Equal(ReadClockedBits(8, 6), address, "The first address after repeated START uses the Hs bit rate");

                RunFor(3);
                Equal(Lines(), sdaHigh, "The master releases SDA before the Hs address ACK");
                portA.OnGPIO(sda, false);
                RunFor(3);
                Equal(Lines(), sclHigh, "The target acknowledges on the ninth Hs clock");
                RunFor(2);
                Equal(Lines(), 0, "The ninth Hs clock falls before the target starts stretching");
                Equal(PendingCommands(), 2, "The physical ACK completes the first Hs address");
                Equal(TransferStatus(), BusBusy, "The physical Hs address ACK keeps the transfer active");

                portA.OnGPIO(scl, false);
                portA.ReleaseExternalInput(sda);
                RunFor(20);
                Equal(Lines(), sdaHigh, "The target stretches SCL after the address ACK while the first data bit is ready");
                Equal(PendingCommands(), 2, "The payload stays queued during the Hs inter-byte stretch");
                portA.ReleaseExternalInput(scl);
                Equal(Lines(), bothHigh, "The first Hs payload clock rises when the target releases SCL");
                RunForNanoseconds(qualificationNanoseconds);

                RunFor(1);
                portA.OnGPIO(sda, false);
                Equal(Lines(), sclHigh, "The external drive pulls SDA low during a transmitted Hs one bit");
                RunFor(1);
                Equal(TransferStatus(), BusBusy, "An externally held SDA does not trigger arbitration loss in Hs mode");
                portA.ReleaseExternalInput(sda);
                RunFor(4);
                Equal(Lines(), sclHigh, "The second Hs payload bit is zero");
                portA.OnGPIO(scl, false);
                RunFor(1);
                portA.ReleaseExternalInput(scl);
                RunForNanoseconds(999);
                Equal(Lines(), sclHigh, "SCL returns high before the scheduled interior falling edge");
                RunForNanoseconds(1);
                Equal(Lines(), 0, "An external low during an interior Hs pulse does not delay the falling edge");
                RunFor(4);
                Equal(0x80u | ReadClockedBits(6, 6), payload, "The remaining Hs payload bits stay on schedule");

                RunFor(3);
                Equal(Lines(), sdaHigh, "The master releases SDA before the Hs payload ACK");
                portA.OnGPIO(sda, false);
                RunFor(3);
                Equal(Lines(), sclHigh, "The target acknowledges the Hs payload");
                RunFor(2);
                Equal(PendingCommands(), 1, "The Hs payload completes on the ninth falling edge after the inter-byte stretch");
                portA.ReleaseExternalInput(sda);
                RunFor(4);
                Equal(Lines(), sclHigh, "STOP raises SCL after the Hs low period with SDA still low");
                RunForNanoseconds(2999);
                Equal(TransferStatus(), BusBusy, "STOP waits for the Hs setup interval");
                RunForNanoseconds(1);
                Equal(Lines(), bothHigh, "Hs STOP leaves both pads released");
                Equal(PendingCommands(), 0, "The Hs write drains the TX FIFO");
                Equal(TransferStatus(), StopFlag, "The Hs write ends with STOPIF");

                bus.WriteDoubleWord(i2c + 0x0c, StopFlag);
                bus.WriteDoubleWord(i2c + 0x1c, 0x100 | address);
                RunForNanoseconds(4999);
                Equal(Lines(), bothHigh, "The bus stays idle for the normal bus-free interval after Hs STOP");
                RunForNanoseconds(1);
                Equal(Lines(), sclHigh, "The next normal START begins after the 5 µs bus-free interval");
                RunForNanoseconds(7999);
                Equal(Lines(), sdaHigh, "The first normal address clock is still low just before its rising edge");
                RunForNanoseconds(1);
                Equal(Lines(), bothHigh, "The next transfer uses the normal SCL period");

                ConfigurePins();
                bus.WriteDoubleWord(i2c + 0x24, monitorSda | 1); // 256 cycles of the divided 1 MHz clock.
                bus.WriteDoubleWord(i2c + 0x1c, 0x300 | controllerCode);
                bus.WriteDoubleWord(i2c + 0x1c, 0x900 | address);
                bus.WriteDoubleWord(i2c + 0x1c, 0x200);
                RunFor(153);
                Equal(Lines(), sdaHigh, "The external target can acknowledge the Hs address while SCL is low");
                portA.OnGPIO(sda, false);
                RunFor(3);
                Equal(Lines(), sclHigh, "The Hs address ACK remains low during the ninth clock");
                RunFor(9);
                Equal(Lines(), sclHigh, "The external target prevents the SDA rising edge at the end of the STOP setup time");
                Equal(TransferStatus() & StopFlag, 0, "Hs STOPIF requires an SDA rising edge while SCL is high");
                Equal(PendingCommands(), 1, "The Hs STOP command remains pending while SDA is held");

                // The raw hold began at 153 µs and qualifies 11 ns later.
                RunForNanoseconds(243_999 + qualificationNanoseconds);
                Equal(TransferStatus(), BusBusy, "SDA is one nanosecond short of the Hs STOP timeout");
                RunForNanoseconds(1);
                Equal(TransferStatus(), BusBusy | timeoutFlag, "A held SDA sets TOIF at 256 divided clocks without STOPIF");
                Equal(PendingCommands(), 1, "The STOP command remains pending during the SDA timeout");
                bus.WriteDoubleWord(i2c + 0x0c, timeoutFlag);
                Equal(TransferStatus(), BusBusy | timeoutFlag, "Writing TOIF cannot clear the held SDA condition");

                portA.OnGPIO(scl, false);
                portA.ReleaseExternalInput(sda);
                RunForNanoseconds(qualificationNanoseconds);
                Equal(TransferStatus(), BusBusy, "SDA rising while SCL is low clears TOIF and leaves STOP pending");
                portA.ReleaseExternalInput(scl);
                Equal(Lines(), bothHigh, "SDA rises before SCL when both external holds are released");
                RunForNanoseconds(qualificationNanoseconds);
                Equal(TransferStatus() & StopFlag, 0, "Releasing SDA while SCL is low does not complete Hs STOP");
                portA.OnGPIO(scl, false);
                portA.OnGPIO(sda, false);
                RunForNanoseconds(qualificationNanoseconds);
                portA.ReleaseExternalInput(scl);
                RunFor(3);
                portA.ReleaseExternalInput(sda);
                Equal(Lines(), bothHigh, "Releasing the held SDA creates a physical STOP while SCL is high");
                RunForNanoseconds(qualificationNanoseconds);
                Equal(TransferStatus(), StopFlag, "The pending Hs STOP completes on the observed rising SDA edge");
                Equal(PendingCommands(), 0, "The physical STOP retires the queued command");

                CheckAddressNack(injectSdaSpike: false);
                CheckAddressNack(injectSdaSpike: true);
                CheckStopWithLateSdaHold();

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(sdaMux, 0);
                bus.WriteDoubleWord(sclMux, 0);
            }

            public void CheckFractionalPLLMasterPins(YuntuGPIO portA)
            {
                const uint clockStatus = 0x4007c008, pllControl = 0x4007c020, pllLocked = 1u << 5;
                const uint i2c = 0x40025000, ipc = ClockControl + 8, pllDividedBySeven = 0x60501, pllDividedByEight = 0x70501;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunctionWithPullUp = (5u << 8) | 3;
                const uint gpioInput = 0x40011010, sdaHigh = 1u << 6, sclHigh = 1u << 7, bothHigh = sdaHigh | sclHigh;
                var previousPLL = bus.ReadDoubleWord(pllControl);
                uint Lines() => bus.ReadDoubleWord(gpioInput) & bothHigh;

                void StartAddress()
                {
                    bus.WriteDoubleWord(ipc, pllDividedBySeven | 2);
                    bus.WriteDoubleWord(ipc, pllDividedBySeven);
                    bus.WriteDoubleWord(i2c + 4, 0x0e160018); // 25 START hold, 23 low, and 1 data valid cycle.
                    bus.WriteDoubleWord(i2c, 1);
                    bus.WriteDoubleWord(i2c + 0x1c, 0x1a0);
                }

                try
                {
                    // FIRC 96 MHz * 25 / (2 * 11) supplies 1,200,000,000/11 Hz to the IPC.
                    bus.WriteDoubleWord(pllControl, 0x00180a11);
                    RunFor(600);
                    Equal(bus.ReadDoubleWord(clockStatus) & pllLocked, pllLocked, "The fractional PLL is locked");
                    portA.ReleaseExternalInput(6);
                    portA.ReleaseExternalInput(7);
                    bus.WriteDoubleWord(sdaMux, i2cFunctionWithPullUp);
                    bus.WriteDoubleWord(sclMux, i2cFunctionWithPullUp);
                    StartAddress();

                    RunForNanoseconds(1604);
                    Equal(Lines(), sclHigh, "SCL waits through 1604 ns of the fractional PLL START hold");
                    RunForNanoseconds(1);
                    Equal(Lines(), 0, "SCL falls at 1605 ns after 25 functional clock cycles");
                    RunForNanoseconds(63);
                    Equal(Lines(), 0, "The first address bit stays low through 1668 ns");
                    RunForNanoseconds(1);
                    Equal(Lines(), sdaHigh, "SDA rises at 1669 ns with the elapsed PLL carrier cycle retained");
                    RunForNanoseconds(1410);
                    Equal(Lines(), sdaHigh, "SCL remains low through 3079 ns");
                    RunForNanoseconds(1);
                    Equal(Lines(), bothHigh, "SCL rises at 3080 ns from the exact PLL ratio");

                    StartAddress();
                    RunForNanoseconds(800); // 12 of the 25 START hold cycles complete at PLL/7.
                    bus.WriteDoubleWord(ipc, pllDividedBySeven & ~1u);
                    RunFor(5);
                    bus.WriteDoubleWord(ipc, pllDividedByEight & ~1u);
                    RunFor(5);
                    Equal(Lines(), sclHigh, "The gated START keeps its pad levels through the IPC divider change");
                    bus.WriteDoubleWord(ipc, pllDividedByEight);
                    RunForNanoseconds(953);
                    Equal(Lines(), sclHigh, "The remaining START hold waits for 13 cycles at PLL/8");
                    RunForNanoseconds(1);
                    Equal(Lines(), 0, "SCL falls at 954 ns after the new clock is enabled");
                    RunForNanoseconds(72);
                    Equal(Lines(), 0, "SDA holds the old level through 1026 ns at PLL/8");
                    RunForNanoseconds(1);
                    Equal(Lines(), sdaHigh, "SDA reaches the first address bit at 1027 ns");
                    RunForNanoseconds(1612);
                    Equal(Lines(), sdaHigh, "SCL remains low through 2639 ns at PLL/8");
                    RunForNanoseconds(1);
                    Equal(Lines(), bothHigh, "SCL rises at 2640 ns after the divider change");
                }
                finally
                {
                    bus.WriteDoubleWord(ipc, pllDividedBySeven | 2);
                    bus.WriteDoubleWord(sdaMux, 0);
                    bus.WriteDoubleWord(sclMux, 0);
                    bus.WriteDoubleWord(pllControl, previousPLL);
                }
            }

            public void CheckUltraFastPinTransfer(YuntuGPIO portA)
            {
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunction = 5u << 8;
                const int sda = 6, scl = 7;
                const uint gpioInput = 0x40011010, sdaHigh = 1u << sda, sclHigh = 1u << scl, bothHigh = sdaHigh | sclHigh;
                const uint pushPull = 1u << 8, outputOnly = 1u << 9, ignoreNack = 1u << 15;
                const uint ultraFastControl = 1 | pushPull | outputOnly | ignoreNack;
                const uint arbitrationLost = 1u << 7, lineLowTimeout = 1u << 8, watchSda = 1u << 15;
                const uint transferFlags = BusBusy | Nack | StopFlag | arbitrationLost | lineLowTimeout | OperationError;

                void CheckPins(uint expected, string message)
                {
                    var drive = (portA.IsDrivingHigh(sda) ? sdaHigh : 0) | (portA.IsDrivingHigh(scl) ? sclHigh : 0);
                    Equal(drive, expected, $"{message} (output drive)");
                    Equal(bus.ReadDoubleWord(gpioInput) & bothHigh, expected, $"{message} (PDIR)");
                }

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(ipc, sircDividedBySix);
                portA.OnGPIO(sda, false);
                portA.OnGPIO(scl, false);
                bus.WriteDoubleWord(sdaMux, i2cFunction);
                bus.WriteDoubleWord(sclMux, i2cFunction);
                bus.WriteDoubleWord(i2c + 4, 0x03040102);
                bus.WriteDoubleWord(i2c + 8, 1);
                bus.WriteDoubleWord(i2c + 0x24, watchSda | 1); // 256 µs line-low timeout.
                CheckPins(0, "The selected pins have no pull-ups or output drive before MEN");
                bus.WriteDoubleWord(i2c, ultraFastControl);
                CheckPins(bothHigh, "Ultra Fast mode actively drives both idle pins high");

                bus.WriteDoubleWord(i2c + 0x1c, 0x1a0);
                bus.WriteDoubleWord(i2c + 0x1c, 0x96);
                bus.WriteDoubleWord(i2c + 0x1c, 0x200);
                CheckPins(sclHigh, "Ultra Fast START drives SDA low with SCL high");
                RunFor(3);
                CheckPins(0, "Ultra Fast SCL falls at 3 µs");
                RunFor(2);
                CheckPins(sdaHigh, "The first address bit drives SDA high at 5 µs");
                RunFor(3);
                CheckPins(bothHigh, "The first address clock rises at 8 µs");
                RunFor(78);
                CheckPins(sdaHigh, "The master drives SDA high before the ninth address clock");
                RunFor(2);
                CheckPins(bothHigh, "The ninth address clock rises at 88 µs with SDA driven high");
                RunFor(10);
                CheckPins(bothHigh, "The first payload bit drives SDA high at 98 µs");
                RunFor(80);
                CheckPins(bothHigh, "The ninth payload clock rises at 178 µs with SDA driven high");
                RunFor(10);
                CheckPins(sclHigh, "STOP raises SCL at 188 µs while SDA stays low");
                RunForNanoseconds(3999);
                CheckPins(sclHigh, "SDA stays low for the programmed STOP setup time");
                RunForNanoseconds(1);
                CheckPins(bothHigh, "STOP drives SDA high at 192 µs");
                Equal((bus.ReadDoubleWord(i2c + 0x14) >> 8) & 7, 0, "The Ultra Fast write drains the TX FIFO");
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, StopFlag, "The Ultra Fast write completes with STOPIF");
                RunFor(65);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, StopFlag, "The held external pins do not raise TOIF");

                bus.WriteDoubleWord(i2c, 0);
                CheckPins(0, "Clearing MEN releases the selected push-pull pads");
                bus.WriteDoubleWord(i2c, ultraFastControl);
                CheckPins(bothHigh, "Re-enabling MEN restores push-pull idle drive");
                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                CheckPins(0, "I2C2 reset releases the push-pull pads");
                Equal(bus.ReadDoubleWord(sdaMux), i2cFunction, "I2C2 reset preserves the SDA alternate function");
                Equal(bus.ReadDoubleWord(sclMux), i2cFunction, "I2C2 reset preserves the SCL alternate function");

                bus.WriteDoubleWord(ipc, I2CClock);
                bus.WriteDoubleWord(i2c + 4, 0x03050102); // Twelve 48 MHz functional cycles per bit, including rise detection.
                bus.WriteDoubleWord(i2c, ultraFastControl);
                bus.WriteDoubleWord(i2c + 0x1c, 0x1a0);
                bus.WriteDoubleWord(i2c + 0x1c, 0x96);
                bus.WriteDoubleWord(i2c + 0x1c, 0x200);
                RunForNanoseconds(187);
                CheckPins(sdaHigh, "At 4 MHz, SCL is still low before the first rising edge at 187.5 ns");
                RunForNanoseconds(1);
                CheckPins(bothHigh, "The first 4 MHz clock rises at the rounded deadline");
                RunForNanoseconds(4603);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & StopFlag, 0, "The 4 MHz STOP has one nanosecond left");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & transferFlags, StopFlag, "The 4 MHz write and STOP complete at 4792 ns");
                CheckPins(bothHigh, "The completed 4 MHz transfer leaves push-pull idle drive");

                bus.WriteDoubleWord(ipc, I2CClock | 2);
                bus.WriteDoubleWord(sdaMux, 0);
                bus.WriteDoubleWord(sclMux, 0);
                portA.ReleaseExternalInput(sda);
                portA.ReleaseExternalInput(scl);
            }

            public void CheckPushPullPinRead(YuntuGPIO portA)
            {
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunctionWithPullUp = (5u << 8) | 3;
                const int sda = 6, scl = 7;
                const uint gpioInput = 0x40011010, sdaHigh = 1u << sda, sclHigh = 1u << scl;
                const uint pushPull = 1u << 8, payload = 0x96;

                uint Lines() => bus.ReadDoubleWord(gpioInput) & (sdaHigh | sclHigh);

                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(ipc, sircDividedBySix);
                portA.ReleaseExternalInput(sda);
                portA.ReleaseExternalInput(scl);
                bus.WriteDoubleWord(sdaMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(sclMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(i2c + 4, 0x03040102);
                bus.WriteDoubleWord(i2c + 8, 1);
                bus.WriteDoubleWord(i2c, 1 | pushPull);
                Expect(portA.IsDrivingHigh(sda) && portA.IsDrivingHigh(scl), "PPEN alone selects active high idle drives");

                bus.WriteDoubleWord(i2c + 0x1c, 0x1a1);
                bus.WriteDoubleWord(i2c + 0x1c, 0x400);
                bus.WriteDoubleWord(i2c + 0x1c, 0x200);
                RunFor(8);
                Expect(portA.IsDrivingHigh(sda) && portA.IsDrivingHigh(scl), "The first transmitted address bit drives both high levels");
                RunFor(78);
                Expect(!portA.IsDrivingHigh(sda), "The master releases SDA for the external address ACK");
                portA.OnGPIO(sda, false);
                portA.OnGPIO(scl, false);
                RunFor(4);
                Equal(Lines(), 0, "The target holds the ninth address clock while driving ACK");
                portA.ReleaseExternalInput(scl);
                Equal(Lines(), sclHigh, "The ninth address clock rises with the external ACK on SDA");
                Expect(!portA.IsDrivingHigh(scl), "The ninth address clock is released to its pull-up");
                RunFor(5);

                for(var bit = 7; bit >= 0; bit--)
                {
                    var dataHigh = (payload & (1u << bit)) != 0;
                    if(dataHigh)
                    {
                        portA.ReleaseExternalInput(sda);
                    }
                    else
                    {
                        portA.OnGPIO(sda, false);
                    }
                    RunFor(5);
                    Expect(!portA.IsDrivingHigh(sda) && portA.IsDrivingHigh(scl), "The target controls SDA during each received data bit");
                    Equal(Lines(), sclHigh | (dataHigh ? sdaHigh : 0), "The pad exposes the target's read data");
                    RunFor(5);
                }
                portA.ReleaseExternalInput(sda);
                RunFor(5);
                Expect(portA.IsDrivingHigh(sda), "The master drives high for its own final NACK");
                RunFor(5);
                Equal(bus.ReadDoubleWord(i2c + 0x1c), payload, "Bidirectional push-pull mode receives into RXFIFO");
                RunFor(9);
                Equal(bus.ReadDoubleWord(i2c + 0x0c) & (BusBusy | Nack | StopFlag), StopFlag, "The push-pull read ends at STOP");

                bus.WriteDoubleWord(i2c, 0);
                Expect(!portA.IsDrivingHigh(sda) && !portA.IsDrivingHigh(scl), "Clearing MEN releases both push-pull pins");
                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(sdaMux, 0);
                bus.WriteDoubleWord(sclMux, 0);
            }

            public void CheckMasterClockDivision(YuntuGPIO portA)
            {
                const uint sircDividedBySeven = 0x60201, sircDividedByFive = 0x40201, fircDividedBySeven = 0x60101;
                const uint masterActive = 1u << 17, lineLowTimeout = 1u << 8;

                void ConfigureClock(uint clock, uint clockTiming = 0, uint idle = 0, uint lineFilter = 0, uint low = 0)
                {
                    bus.WriteDoubleWord(ClockControl, clock | 2);
                    bus.WriteDoubleWord(ClockControl, clock);
                    bus.WriteDoubleWord(Timing, clockTiming);
                    bus.WriteDoubleWord(Filter, lineFilter);
                    bus.WriteDoubleWord(Timeout, (idle << 16) | low);
                    bus.WriteDoubleWord(Interrupts, StopFlag | lineLowTimeout);
                    bus.WriteDoubleWord(Control, 1);
                }

                void QueueRead()
                {
                    Command(0x1a1);
                    Command(0x400);
                    Command(0x200);
                }

                ConfigureClock(sircDividedBySeven, idle: 12);
                portA.OnGPIO(3, false);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);
                QueueRead();
                portA.OnGPIO(3, true);
                RunForNanoseconds(6999);
                Equal(bus.ReadDoubleWord(Status) & masterActive, 0, "START waits for twelve full functional clock cycles");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterActive, masterActive, "START is issued at 7000 ns after SCL release");
                RunForNanoseconds(41_999);
                Equal(RxCount, 0, "RX remains empty one ns before the final data clock");
                RunForNanoseconds(1);
                Equal(RxCount, 1, "The data byte reaches the FIFO at 49000 ns");
                RunForNanoseconds(2333);
                Expect(!controller.MasterIRQ.IsSet, "STOP remains pending before its SCL period ends");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "STOP raises the IRQ at 51334 ns after release");
                Expect(controller.MasterTrigger.IsSet, "The STOP also raises the master trigger");
                RunForNanoseconds(582);
                Expect(controller.MasterTrigger.IsSet, "The master trigger is high one ns before its source-cycle deadline");
                RunForNanoseconds(1);
                Expect(!controller.MasterTrigger.IsSet, "The master trigger keeps the fractional phase of the STOP");

                ConfigureClock(sircDividedBySeven, idle: 1, lineFilter: 1u << 24, low: 1);
                portA.OnGPIO(3, false);
                RunForNanoseconds(150_499);
                Expect(!controller.MasterIRQ.IsSet, "The filtered low has not timed out one ns early");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "The timeout keeps the input filter phase and expires at 150500 ns");
                QueueRead();
                portA.OnGPIO(3, true);
                RunForNanoseconds(1749);
                Equal(bus.ReadDoubleWord(Status) & masterActive, 0, "START waits through the input filter and the idle cycle");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterActive, masterActive, "Idle qualification retains the phase of the filtered release");

                ConfigureClock(fircDividedBySeven, clockTiming: 0x01000000); // 35 FIRC cycles per SCL period.
                QueueRead();
                RunForNanoseconds(3281);
                Equal(TxCount, 3, "The address has not completed at 3281 ns");
                RunForNanoseconds(1);
                Equal(TxCount, 1, "The address completes at its rounded deadline");
                RunForNanoseconds(3280);
                Equal(RxCount, 0, "RX stays empty at 6562 ns");
                RunForNanoseconds(1);
                Equal(RxCount, 1, "The received byte keeps the address phase and arrives at 6563 ns");
                RunForNanoseconds(364);
                Expect(!controller.MasterIRQ.IsSet, "STOP is still pending at 6927 ns");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "STOP keeps the phase of both preceding bytes");

                ConfigureClock(sircDividedBySeven);
                QueueRead();
                RunForNanoseconds(2000); // Three complete functional cycles and part of the fourth one.
                bus.WriteDoubleWord(ClockControl, sircDividedBySeven & ~1u);
                bus.WriteDoubleWord(ClockControl, sircDividedByFive & ~1u);
                RunForNanoseconds(10_000);
                bus.WriteDoubleWord(ClockControl, sircDividedByFive);
                RunForNanoseconds(13_749);
                Equal(TxCount, 3, "The paused address waits until its last cycle at the new divider");
                RunForNanoseconds(1);
                Equal(TxCount, 1, "The address retains the three completed functional cycles across the change");
                RunForNanoseconds(14_999);
                Equal(RxCount, 0, "The data byte uses the new divider");
                RunForNanoseconds(1);
                Equal(RxCount, 1, "The byte is received after 15000 ns with the new divider");
                RunForNanoseconds(1667);
                Expect(controller.MasterIRQ.IsSet, "STOP completes the transfer after the clock change");
            }

            public void CheckMasterArbitration(YuntuGPIO portA)
            {
                const uint arbitrationLost = 1u << 7, masterActive = 1u << 17, addressValid = 1u << 3;
                const uint peerBase = 0x40024000, peerClock = ClockControl + 4, peerStatus = peerBase + 0x10c;
                const uint start = 0x154, stop = 0x200, masterState = BusBusy | masterActive;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Timeout, 12u << 16); // Twelve divided clocks or 1 us after a STOP.
                bus.WriteDoubleWord(Interrupts, arbitrationLost);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(peerBase + 0x11c, 0x54);
                bus.WriteDoubleWord(peerBase + 0x100, 1);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(0x40012008, 3u << 8);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);

                Command(start); // 0x54 starts with a zero bit followed by a one bit.
                Command(stop);
                RunFor(1);
                portA.OnGPIO(2, false);
                RunForNanoseconds(16_499);
                Expect(!controller.MasterIRQ.IsSet, "A low level during the first zero bit leaves arbitration intact");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "A low level during the second address bit raises the arbitration IRQ");
                Equal(bus.ReadDoubleWord(Status) & (masterState | arbitrationLost | StopFlag), BusBusy | arbitrationLost,
                    "The master becomes inactive while the external controller owns the bus");
                Equal(TxCount, 2, "The lost address and queued STOP remain in TXFIFO for firmware to discard");
                Equal(bus.ReadDoubleWord(peerStatus) & (addressValid | StopFlag), 0, "The losing address produces neither a target match nor a STOP");

                bus.WriteDoubleWord(TxFifo, 1u << 15);
                bus.WriteDoubleWord(Status, arbitrationLost);
                Expect(!controller.MasterIRQ.IsSet, "W1C acknowledges ARBIF while BUSY still tracks the other controller");
                Command(start);
                Command(stop);
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                RunFor(2);
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "Releasing SDA while SCL is low does not end the other transfer");
                portA.OnGPIO(2, false);
                RunFor(1);
                portA.OnGPIO(2, true);
                RunForNanoseconds(999);
                Equal(bus.ReadDoubleWord(Status) & masterState, 0, "The observed STOP schedules a full bus-idle interval");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterState, masterState, "The queued retry starts when the bus is free");

                RunForNanoseconds(80_001);
                portA.OnGPIO(2, false); // The ninth clock is the target's ACK, not a transmitted data bit.
                RunForNanoseconds(9999);
                Equal(bus.ReadDoubleWord(Status) & arbitrationLost, 0, "A low ACK does not cause loss of arbitration");
                portA.OnGPIO(2, true);
                RunFor(10);
                Equal(bus.ReadDoubleWord(Status) & (masterState | StopFlag | Nack), StopFlag, "The retried address and STOP complete normally");

                bus.ReadDoubleWord(peerBase + 0x120);
                bus.WriteDoubleWord(peerStatus, StopFlag);
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Interrupts, arbitrationLost);
                Command(start);
                Command(0x01); // The only one bit is the last bit of the data byte.
                Command(stop);
                RunFor(150); // The address is complete and six data bits have passed.
                Equal(bus.ReadDoubleWord(peerStatus) & addressValid, addressValid, "The target accepted the address before the data collision");
                portA.OnGPIO(2, false);
                RunFor(6);
                bus.WriteDoubleWord(ClockControl, I2CClock & ~1u);
                RunFor(20);
                Equal(bus.ReadDoubleWord(Status) & arbitrationLost, 0, "A pending arbitration sample waits while the clock is gated");
                bus.WriteDoubleWord(ClockControl, I2CClock);
                RunForNanoseconds(11_499);
                Expect(!controller.MasterIRQ.IsSet, "The last data bit is still pending one ns before its resumed sample");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "Arbitration detects the conflicting data bit after the remaining active cycles");
                Equal(bus.ReadDoubleWord(peerBase + 0x114), 0x10000, "The peer does not receive the losing data byte");
                Equal(bus.ReadDoubleWord(peerStatus) & StopFlag, 0, "Losing data arbitration does not generate a target STOP");

                portA.OnGPIO(2, true);
                RunFor(100);
                Equal(TxCount, 2, "The FIFO stays paused until firmware acknowledges the error, even after STOP");
                Equal(bus.ReadDoubleWord(Status) & (masterState | arbitrationLost), arbitrationLost, "The external STOP leaves only ARBIF latched");
            }

            public void CheckReadAcknowledgementArbitration(YuntuGPIO portA)
            {
                const uint arbitrationLost = 1u << 7, masterActive = 1u << 17;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(0x40012008, 3u << 8);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);
                bus.WriteDoubleWord(Interrupts, arbitrationLost);
                target.Write(new byte[] { 0x30, 0xD3, 0xE7 });
                target.Write(new byte[] { 0x30 });
                var completedTransfers = target.Transmissions;
                Command(0x1a1); // Read from the attached 7-bit target.
                Command(0x401); // Receive two data bytes at 100 kbit/s.
                Command(0x200);

                RunFor(171);
                portA.OnGPIO(2, false); // Both controllers acknowledge the first byte.
                RunFor(8);
                Expect(!controller.MasterIRQ.IsSet, "A shared ACK on the first byte preserves arbitration");
                portA.OnGPIO(2, true);
                RunFor(82);
                Equal(RxCount, 1, "The first byte reaches the FIFO before the contested ACK");
                portA.OnGPIO(2, false); // The other controller ACKs while this controller sends NACK.
                RunForNanoseconds(6499);
                Expect(!controller.MasterIRQ.IsSet, "The final ACK arbitration sample is still pending");
                RunForNanoseconds(1);
                Expect(controller.MasterIRQ.IsSet, "A dominant ACK defeats the local NACK on the ninth clock");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | masterActive | arbitrationLost | StopFlag | Nack), BusBusy | arbitrationLost,
                    "The winner retains the bus without a local STOP or a target NACK");
                Equal(RxCount, 2, "Both data bytes were received by the time the controller lost arbitration");
                Equal(bus.ReadDoubleWord(Data), 0xD3, "The first byte is still readable");
                Equal(bus.ReadDoubleWord(Data), 0xE7, "The data bits preceding the contested ACK are still readable");
                Equal(TxCount, 1, "The local STOP remains queued");

                RunFor(20);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | arbitrationLost | StopFlag), BusBusy | arbitrationLost,
                    "The losing controller does not complete its queued STOP");
                Equal(target.Transmissions, completedTransfers, "The losing controller does not signal the target's transfer completion");
                portA.OnGPIO(2, true); // The winner issues STOP.
                bus.WriteDoubleWord(TxFifo, 1u << 15);
                bus.WriteDoubleWord(Status, arbitrationLost);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | arbitrationLost | StopFlag), 0,
                    "External STOP and W1C release the bus and clear the error");
            }

            public void CheckExternalStartAndStop(YuntuGPIO portA)
            {
                const uint arbitrationLost = 1u << 7, masterActive = 1u << 17, masterState = BusBusy | masterActive;
                const uint start = 0x1a0, stop = 0x200, slaveControl = Base + 0x100, slaveStatus = Base + 0x10c;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Control, 0);
                bus.WriteDoubleWord(slaveControl, 1);
                bus.WriteDoubleWord(Timeout, 12u << 16); // 1 us of idle time after STOP.
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(0x40012008, 3u << 8);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);

                portA.OnGPIO(3, false);
                portA.OnGPIO(2, false);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0, "Changing SDA with SCL low is a data transition");
                portA.OnGPIO(2, false);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "An external START sets BUSY in target-only mode");
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(Control, 1);
                Command(start);
                Command(stop);
                RunFor(5);
                Equal(TxCount, 2, "A local START waits while the other controller transmits a high bit");
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "BUSY survives an external high data bit");

                portA.OnGPIO(2, false); // Repeated START.
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "An external repeated START keeps the bus busy");
                portA.OnGPIO(2, true);
                RunForNanoseconds(400);
                portA.OnGPIO(2, false);
                RunFor(2);
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "A new external START cancels idle qualification");
                portA.OnGPIO(2, true);
                RunForNanoseconds(999);
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "An external STOP lets the newly enabled master qualify idle");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), 0, "An unaddressed target does not raise STOPIF");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterState, masterState, "The controller starts at the idle deadline");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (masterState | StopFlag), StopFlag, "The local transfer ends normally after the external frame");

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                bus.WriteDoubleWord(ClockControl, I2CClock);
                bus.WriteDoubleWord(Filter, 2u << 16); // Three functional cycles to qualify an SDA change.
                bus.WriteDoubleWord(Control, 1);
                portA.OnGPIO(2, false);
                RunForNanoseconds(40);
                portA.OnGPIO(2, true);
                RunFor(1);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, 0, "A filtered SDA glitch does not count as START");
                portA.OnGPIO(2, false);
                RunForNanoseconds(62);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, 0, "An external START waits for SDA qualification");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, BusBusy, "A qualified SDA fall is an external START");
                portA.OnGPIO(2, true);
                RunForNanoseconds(62);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, BusBusy, "An external STOP waits for SDA qualification");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & BusBusy, 0, "A qualified SDA rise is an external STOP");

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Interrupts, arbitrationLost);
                Command(0x154); // First address bit is zero, second is one.
                RunFor(6);
                portA.OnGPIO(2, false);
                RunFor(1);
                portA.OnGPIO(2, true);
                Expect(!controller.MasterIRQ.IsSet, "An external SDA toggle cannot change the line while the master drives zero");
                RunFor(9); // 16 us, inside the second bit's high phase and before its midpoint.
                portA.OnGPIO(2, false);
                Expect(controller.MasterIRQ.IsSet, "An unexpected START causes arbitration loss before the sample midpoint");
                Equal(bus.ReadDoubleWord(Status) & (masterState | arbitrationLost | StopFlag), BusBusy | arbitrationLost,
                    "The START conflict leaves the bus to the external controller");
                portA.OnGPIO(2, true);

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Interrupts, arbitrationLost);
                Command(0x154);
                RunFor(11); // SDA is allowed to change during the second bit's low phase.
                portA.OnGPIO(2, false);
                Expect(!controller.MasterIRQ.IsSet, "A falling data edge during SCL low is not a START");
                RunFor(5);
                portA.OnGPIO(2, true);
                Expect(controller.MasterIRQ.IsSet, "An unexpected STOP during the high phase causes arbitration loss");
                Equal(bus.ReadDoubleWord(Status) & (masterState | arbitrationLost | StopFlag), arbitrationLost,
                    "The observed STOP releases BUSY without setting the local STOP flag");
                bus.WriteDoubleWord(Status, arbitrationLost);
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
            }

            public void CheckMasterBusRecoveryAfterReset(YuntuGPIO portA)
            {
                const uint masterActive = 1u << 17, masterState = BusBusy | masterActive;
                const uint pinSda = 0x40012008, pinScl = 0x4001200c;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                Configure();
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(pinSda, 3u << 8);
                bus.WriteDoubleWord(pinScl, 3u << 8);
                portA.OnGPIO(2, false); // A target keeps SDA low after the master resets.

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                bus.WriteDoubleWord(ClockControl, I2CClock);
                CheckResetValues();
                bus.WriteDoubleWord(Timing, 0x3b3b0000);
                bus.WriteDoubleWord(Filter, 2);
                bus.WriteDoubleWord(Timeout, 12u << 16); // 1 us with both lines high.
                bus.WriteDoubleWord(Control, 1);
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "MEN observes SDA held low across reset");

                Command(0x1a0);
                Command(0x200);
                RunFor(5);
                Equal(TxCount, 2, "START remains queued while the target holds SDA low");
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                RunFor(2);
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "SDA release while SCL is low does not free the bus");
                portA.OnGPIO(3, true);
                RunForNanoseconds(999);
                Equal(bus.ReadDoubleWord(Status) & masterState, BusBusy, "BUSY persists until the high lines qualify as idle");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(Status) & masterState, masterState, "START begins once the recovered lines qualify as idle");
                RunFor(100);
                Equal(bus.ReadDoubleWord(Status) & (masterState | StopFlag), StopFlag, "the first transfer after recovery completes");
            }

            public void CheckMasterPadRecoveryAfterMachineReset(IMachine machine, YuntuGPIO portA)
            {
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cAltWithPullUp = (5u << 8) | 3;
                const uint masterStatus = i2c + 0xc, masterData = i2c + 0x1c, masterTimeout = i2c + 0x24;
                const uint active = 1u << 17, masterState = BusBusy | active;
                const int sda = 6, scl = 7;

                bus.WriteDoubleWord(sdaMux, i2cAltWithPullUp);
                bus.WriteDoubleWord(sclMux, i2cAltWithPullUp);
                portA.OnGPIO(scl, false);
                portA.OnGPIO(sda, false);
                try
                {
                    machine.Reset();
                    ((YuntuCortexM)machine["sysbus.cpu"]).IsHalted = true;
                    Equal(bus.ReadDoubleWord(sdaMux), 0, "Machine reset disconnects the SDA mux");
                    Equal(bus.ReadDoubleWord(sclMux), 0, "Machine reset disconnects the SCL mux");
                    Expect(portA.HasExternalLevel(sda) && !portA.IsExternalHigh(sda) &&
                        portA.HasExternalLevel(scl) && !portA.IsExternalHigh(scl), "Machine reset preserves the external line holders");

                    bus.WriteDoubleWord(ipc, sircDividedBySix);
                    bus.WriteDoubleWord(sdaMux, i2cAltWithPullUp);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterState, 0, "Reconnecting held SDA with both roles disabled does not latch START");
                    bus.WriteDoubleWord(sclMux, i2cAltWithPullUp);
                    bus.WriteDoubleWord(i2c + 4, 0x03040102);
                    bus.WriteDoubleWord(i2c + 8, 1); // 1 MHz divided functional clock, 100 kbit/s SCL.
                    bus.WriteDoubleWord(masterTimeout, 1u << 16);
                    bus.WriteDoubleWord(i2c, 1);
                    bus.WriteDoubleWord(masterData, 0x1a0);

                    portA.ReleaseExternalInput(sda);
                    RunFor(20);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterState, BusBusy, "SCL still holds off START after SDA releases");
                    portA.ReleaseExternalInput(scl);
                    RunForNanoseconds(999);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterState, BusBusy, "Both lines must stay high for one divided clock");
                    RunForNanoseconds(1);
                    Equal(bus.ReadDoubleWord(masterStatus) & masterState, masterState, "The queued address starts without requiring a synthetic STOP");
                    RunFor(110);
                    Equal(bus.ReadDoubleWord(masterStatus) & (masterState | Nack | StopFlag), Nack | StopFlag,
                        "The unanswered pin address completes normally after recovery");
                }
                finally
                {
                    bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                    bus.WriteDoubleWord(sdaMux, 0);
                    bus.WriteDoubleWord(sclMux, 0);
                    portA.ReleaseExternalInput(sda);
                    portA.ReleaseExternalInput(scl);
                }
            }

            public void CheckTargetPowerDown(IMachine machine)
            {
                const int sda = 6, scl = 7;
                const ulong i2c2 = 0x40025000, ipc37 = ClockControl + 8;
                const ulong pinControlA = 0x40012000, gpioInput = 0x40011010;
                const ulong slaveControl = i2c2 + 0x100, slaveStatus = i2c2 + 0x10c, slaveInterrupts = i2c2 + 0x110;
                const ulong slaveAddress = i2c2 + 0x11c, receivedAddress = i2c2 + 0x120;
                const uint busClockOnly = 1, softwareReset = 2, alt5 = 5u << 8, addressValid = 1u << 3;
                const byte writeAddress = 0x54;
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                var portA = (YuntuGPIO)machine["sysbus.gpioa"];
                var target = (YuntuI2C)machine["sysbus.i2c2"];

                bus.WriteDoubleWord(ipc37, busClockOnly | softwareReset);
                bus.WriteDoubleWord(ipc37, busClockOnly);
                bus.WriteDoubleWord(pinControlA + sda * sizeof(uint), alt5);
                bus.WriteDoubleWord(pinControlA + scl * sizeof(uint), alt5);
                bus.WriteDoubleWord(slaveAddress, writeAddress);
                bus.WriteDoubleWord(slaveInterrupts, addressValid);
                bus.WriteDoubleWord(slaveControl, 1); // External SCL supplies the unfiltered target.

                try
                {
                    Expect(SendAddress(), "I2C2 acknowledges its address on PA6/PA7 in Active with only the bus gate open");
                    Expect(target.SlaveIRQ.IsSet, "The Active address raises the I2C2 target interrupt");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000u | writeAddress, "The Active address reaches SRADDR");

                    scu.SetPowerMode(YuntuPowerMode.PowerDown);
                    Expect(scu.IsPowerDown, "The second address is sent during effective PowerDown");
                    Expect(!SendAddress(), "I2C2 does not acknowledge a fresh pin address in PowerDown");
                    Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "The PowerDown address does not reach SRADDR");
                    Expect(!target.SlaveIRQ.IsSet, "The PowerDown address does not raise the I2C2 target interrupt");
                }
                finally
                {
                    scu.SetPowerMode(YuntuPowerMode.Active);
                    bus.WriteDoubleWord(ipc37, busClockOnly | softwareReset);
                    bus.WriteDoubleWord(pinControlA + sda * sizeof(uint), 0);
                    bus.WriteDoubleWord(pinControlA + scl * sizeof(uint), 0);
                    portA.ReleaseExternalInput(sda);
                    portA.ReleaseExternalInput(scl);
                }

                bool SendAddress()
                {
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    portA.OnGPIO(sda, false);
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        portA.OnGPIO(scl, false);
                        portA.OnGPIO(sda, (writeAddress & (1 << bit)) != 0);
                        portA.OnGPIO(scl, true);
                    }
                    portA.OnGPIO(scl, false);
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    var acknowledged = (bus.ReadDoubleWord(gpioInput) & (1u << sda)) == 0;
                    portA.OnGPIO(scl, false);
                    portA.OnGPIO(sda, false);
                    portA.OnGPIO(scl, true);
                    portA.OnGPIO(sda, true);
                    return acknowledged;
                }
            }

            public void CheckExternalTargetTransfer(YuntuGPIO portA, bool liveReceiveStallOnly = false)
            {
                const uint slaveControl = Base + 0x100, slaveStatus = Base + 0x10c, slaveInterrupts = Base + 0x110;
                const uint slaveData = Base + 0x114, slaveAck = Base + 0x118, slaveAddress = Base + 0x11c;
                const uint receivedAddress = Base + 0x120, gpioInput = 0x40011010;
                const uint addressValid = 1u << 3, ackRequested = 1u << 2, repeatedStart = 1u << 5, masterActive = 1u << 17;
                const uint arbitrationLost = 1u << 7, busClockOnly = 1;
                const uint receiveStall = 1u << 6, receiveReset = 1u << 12;
                const uint transmitStall = 1u << 7, transmitReset = 1u << 13;
                ulong edgeDelay = 0;
                bool SdaHigh() => (bus.ReadDoubleWord(gpioInput) & (1u << 2)) != 0;
                bool SclHigh() => (bus.ReadDoubleWord(gpioInput) & (1u << 3)) != 0;

                void SetPin(int pin, bool high)
                {
                    portA.OnGPIO(pin, high);
                    if(edgeDelay != 0)
                    {
                        RunForNanoseconds(edgeDelay);
                    }
                }

                void Start()
                {
                    SetPin(2, true);
                    SetPin(3, true);
                    SetPin(2, false);
                }

                void Stop()
                {
                    SetPin(3, false);
                    SetPin(2, false);
                    SetPin(3, true);
                    SetPin(2, true);
                }

                void WriteBits(byte value, int firstBit = 7)
                {
                    for(var bit = firstBit; bit >= 0; bit--)
                    {
                        SetPin(3, false);
                        SetPin(2, (value & (1 << bit)) != 0);
                        SetPin(3, true);
                    }
                }

                bool ReadAck(bool externalAck = false)
                {
                    SetPin(3, false);
                    SetPin(2, !externalAck);
                    SetPin(3, true);
                    Expect(SclHigh(), "The ACK is sampled only when SCL has risen for the ninth clock");
                    var ack = !SdaHigh();
                    SetPin(3, false);
                    return ack;
                }

                byte ReadByte(bool ack)
                {
                    byte data = 0;
                    SetPin(2, true);
                    for(var bit = 0; bit < 8; bit++)
                    {
                        SetPin(3, true);
                        data = (byte)((data << 1) | (SdaHigh() ? 1 : 0));
                        SetPin(3, false);
                    }
                    SetPin(2, !ack);
                    SetPin(3, true);
                    SetPin(3, false);
                    SetPin(2, true);
                    return data;
                }

                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                bus.WriteDoubleWord(ClockControl, busClockOnly); // CLKEN=1, SRCSEL=0.
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                bus.WriteDoubleWord(0x40012008, 3u << 8);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveInterrupts, addressValid | RxReady | repeatedStart | StopFlag | ackRequested);
                bus.WriteDoubleWord(slaveControl, 1);

                if(liveReceiveStallOnly)
                {
                    CheckLiveReceiveStall();
                    return;
                }

                Start();
                WriteBits(0x54);
                Expect(ReadAck(), "The target acknowledges its address with no functional clock");
                Expect(controller.SlaveIRQ.IsSet, "ADDRIE signals a pin address with no functional clock");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR captures the asynchronous write address");
                WriteBits(0xd3);
                Expect(ReadAck(), "The target acknowledges received data using the external SCL");
                Expect(controller.SlaveIRQ.IsSet, "RXIE signals the externally clocked data byte");
                Equal(bus.ReadDoubleWord(slaveData), 0xd3, "SDATA captures the externally clocked byte");

                bus.WriteDoubleWord(slaveData, 0x96);
                Start();
                WriteBits(0x55);
                Expect(ReadAck(), "The target acknowledges a repeated START for read with no functional clock");
                Equal(bus.ReadDoubleWord(slaveStatus) & repeatedStart, repeatedStart, "The external repeated START sets RSIF");
                bus.WriteDoubleWord(slaveStatus, repeatedStart);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "SRADDR captures the externally clocked read direction");
                Equal(ReadByte(false), 0x96, "The target shifts out SDATA on the external SCL");

                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | masterActive | StopFlag), StopFlag,
                    "External STOP terminates the transfer with no functional clock");
                Expect(controller.SlaveIRQ.IsSet, "STOPIE signals the externally clocked STOP");
                bus.WriteDoubleWord(slaveStatus, StopFlag);
                Expect(!controller.SlaveIRQ.IsSet, "Acknowledging STOP leaves no pending target IRQ");
                bus.WriteDoubleWord(ClockControl, I2CClock);

                CheckOperationErrors();

                Start();
                WriteBits(0x56);
                Expect(!ReadAck(), "An external address with no match leaves SDA released in the ACK slot");
                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | StopFlag), 0, "An unmatched external address has no target status");

                void CheckOperationErrors()
                {
                    const uint targetOperationError = 1u << 13;
                    bus.WriteDoubleWord(slaveInterrupts, targetOperationError);

                    Start();
                    WriteBits(0x54);
                    Expect(ReadAck(), "The first address fits in SRADDR");
                    Expect(!controller.SlaveIRQ.IsSet, "The first address does not raise OPERRIE");
                    Start();
                    WriteBits(0x54);
                    ReadAck();
                    CheckAndClearError(addressValid, "A new address arrives before SRADDR was read with ADRSTALL disabled");
                    bus.ReadDoubleWord(receivedAddress);
                    Stop();

                    Start();
                    WriteBits(0x54);
                    Expect(ReadAck(), "The overrun write address is acknowledged");
                    bus.ReadDoubleWord(receivedAddress);
                    WriteBits(0x3c);
                    Expect(ReadAck(), "The first data byte fits in SDATA");
                    Expect(!controller.SlaveIRQ.IsSet, "The first data byte does not raise OPERRIE");
                    WriteBits(0x7b);
                    ReadAck();
                    CheckAndClearError(RxReady, "A second byte arrives before SDATA was read with RXSTALL disabled");
                    bus.ReadDoubleWord(slaveData);
                    Stop();

                    Start();
                    WriteBits(0x55);
                    Expect(!controller.SlaveIRQ.IsSet, "The read address alone does not raise OPERRIE");
                    Expect(ReadAck(), "The read address is acknowledged before the target needs SDATA");
                    CheckAndClearError(addressValid, "The target begins shifting a byte with TXSTALL disabled and SDATA empty");
                    bus.ReadDoubleWord(receivedAddress);
                    ReadByte(ack: false);
                    Stop();

                    bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag);
                    bus.WriteDoubleWord(slaveInterrupts, addressValid | RxReady | repeatedStart | StopFlag | ackRequested);

                    void CheckAndClearError(uint dataFlag, string message)
                    {
                        Equal(bus.ReadDoubleWord(slaveStatus) & (targetOperationError | dataFlag), targetOperationError | dataFlag, message);
                        Expect(controller.SlaveIRQ.IsSet, "OPERRIE reports the slave error");
                        bus.WriteDoubleWord(slaveStatus, targetOperationError);
                        Equal(bus.ReadDoubleWord(slaveStatus) & (targetOperationError | dataFlag), dataFlag,
                            "OPERRIF W1C preserves the pending address or data flag");
                        Expect(!controller.SlaveIRQ.IsSet, "Clearing OPERRIF drops the slave error interrupt");
                    }
                }

                Start();
                WriteBits(0x54);
                Expect(ReadAck(), "The target acknowledges its 7-bit address on the selected SDA pin");
                Expect(controller.SlaveIRQ.IsSet, "The address received through the pins raises the target IRQ");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR publishes the address and write direction");
                WriteBits(0xa5);
                Expect(ReadAck(), "A received byte gets an ACK on SDA");
                Equal(bus.ReadDoubleWord(slaveData), 0xa5, "SDATA receives the external byte in MSB-first order");

                Start();
                WriteBits(0x55);
                bus.WriteDoubleWord(slaveData, 0x39);
                Expect(ReadAck(), "The target acknowledges its read address after repeated START");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "SRADDR publishes the repeated START read direction");
                Equal(bus.ReadDoubleWord(slaveStatus) & repeatedStart, repeatedStart, "Repeated START is latched for an addressed target");
                Equal(ReadByte(ack: false), 0x39, "The read reply drives the SDA bits and releases SDA for the controller NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | masterActive | TxReady), BusBusy,
                    "A pin NACK ends data activity but keeps the addressed bus busy");
                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | masterActive | StopFlag), StopFlag, "STOP ends the target transfer and raises its flag");
                bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag);
                Expect(!controller.SlaveIRQ.IsSet, "Acknowledging target flags lowers the IRQ");

                const uint ignoreNack = 1u << 15;
                bus.WriteDoubleWord(slaveControl, 1 | ignoreNack);
                Start();
                WriteBits(0x55);
                bus.WriteDoubleWord(slaveData, 0xc5);
                Expect(ReadAck(), "The target acknowledges the IGACK test read address");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "IGACK starts with an ordinary read address");
                bus.WriteDoubleWord(slaveData, 0x6f);
                Equal(ReadByte(ack: false), 0xc5, "The controller leaves SDA high on the first ninth clock");
                Equal(bus.ReadDoubleWord(slaveStatus) & (masterActive | TxReady), masterActive | TxReady,
                    "IGACK keeps the address active and makes the next empty TX buffer visible");
                bus.WriteDoubleWord(slaveControl, 1);
                Equal(ReadByte(ack: false), 0x6f, "The target sends the next byte after the ignored NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (masterActive | TxReady), 0,
                    "Clearing IGACK lets the next NACK terminate the read");
                Stop();

                void LoseTargetArbitration()
                {
                    bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag | arbitrationLost);
                    Start();
                    WriteBits(0x55);
                    bus.WriteDoubleWord(slaveData, 0x80);
                    Expect(ReadAck(), "The arbitration test starts with an addressed target transmitter");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "Firmware consumes the read address before arbitration");
                    Expect(!controller.SlaveIRQ.IsSet, "No target interrupt is pending before arbitration");
                    Expect(SdaHigh(), "The target releases SDA for the first transmitted bit");
                    portA.OnGPIO(2, false);
                    portA.OnGPIO(3, true);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (arbitrationLost | BusBusy | masterActive), arbitrationLost | BusBusy,
                        "A dominant first bit raises ARBIF and leaves the bus busy");
                    Expect(controller.SlaveIRQ.IsSet, "ARBIE delivers arbitration loss to the firmware");
                    portA.OnGPIO(3, false);
                    bus.WriteDoubleWord(slaveStatus, arbitrationLost);
                    Expect(!controller.SlaveIRQ.IsSet, "Clearing ARBIF lowers the IRQ");
                    portA.OnGPIO(2, true);
                    portA.OnGPIO(3, true);
                    Expect(SdaHigh(), "Clearing ARBIF leaves the remaining reply bits undriven");
                    portA.OnGPIO(3, false);
                }

                bus.WriteDoubleWord(slaveInterrupts, arbitrationLost | repeatedStart | StopFlag);
                LoseTargetArbitration();
                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & (StopFlag | BusBusy), StopFlag,
                    "STOP is still reported for the last matched address after arbitration loss");
                Expect(controller.SlaveIRQ.IsSet, "STOPIE signals the end of the lost transfer");

                bus.WriteDoubleWord(slaveControl, 1 | ignoreNack);
                LoseTargetArbitration();
                Start();
                Equal(bus.ReadDoubleWord(slaveStatus) & (repeatedStart | masterActive | BusBusy), repeatedStart | BusBusy,
                    "Repeated START reports the previous match and resumes address decoding");
                Expect(controller.SlaveIRQ.IsSet, "RSIE signals the repeated START after arbitration loss");
                WriteBits(0x54);
                Expect(ReadAck(), "The target can acknowledge its next address after arbitration loss");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR publishes the new write transaction");
                WriteBits(0x71);
                Expect(ReadAck(), "The recovered target acknowledges a new byte");
                Equal(bus.ReadDoubleWord(slaveData), 0x71, "SDATA receives the new transaction after the collision");
                Stop();
                bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag);

                const uint ackStall = 1u << 5;
                bus.WriteDoubleWord(slaveControl, 1 | ackStall | transmitReset);
                bus.WriteDoubleWord(slaveInterrupts, TxReady);
                Start();
                WriteBits(0x55);
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | ackRequested), addressValid | ackRequested,
                    "The matching read address is available before the firmware decides whether to ACK");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "SRADDR reports the matching seven-bit read address");
                bus.WriteDoubleWord(slaveAck, 1);
                Expect(!ReadAck(), "SACK sends NACK on the ninth clock of the matched read address");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | masterActive | TxReady), BusBusy,
                    "A target rejecting a seven-bit read address stays inactive without requesting TX data");
                Expect(!controller.SlaveIRQ.IsSet, "TXIE does not report a transmit request for a rejected address");
                Stop();
                bus.WriteDoubleWord(slaveAck, 0);
                bus.WriteDoubleWord(slaveStatus, StopFlag);

                bus.WriteDoubleWord(slaveInterrupts, arbitrationLost);
                Start();
                WriteBits(0x56);
                Expect(ReadAck(externalAck: true), "Another target acknowledges the unmatched address");
                Equal(bus.ReadDoubleWord(slaveStatus) & arbitrationLost, 0, "An unaddressed target does not arbitrate the ACK");
                Expect(!controller.SlaveIRQ.IsSet, "Another target's ACK does not raise a local interrupt");
                Stop();

                Start();
                WriteBits(0x54);
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "Firmware reads the address before deciding to NACK");
                bus.WriteDoubleWord(slaveAck, 1);
                Expect(SdaHigh(), "The matched target releases SDA to send NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & arbitrationLost, 0, "ARBIF is clear before the ninth clock");
                Expect(ReadAck(externalAck: true), "The other target holds SDA low on the ninth clock");
                Equal(bus.ReadDoubleWord(slaveStatus) & arbitrationLost, arbitrationLost, "A dominant ACK defeats the matched target's NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | masterActive), BusBusy, "The losing target stops while the bus stays busy");
                Expect(controller.SlaveIRQ.IsSet, "The ACK collision raises ARBIE");
                bus.WriteDoubleWord(slaveStatus, arbitrationLost);
                Equal(bus.ReadDoubleWord(slaveStatus) & arbitrationLost, 0, "W1C clears the ACK arbitration flag");
                Expect(!controller.SlaveIRQ.IsSet, "Clearing ARBIF lowers the target IRQ");
                WriteBits(0x42);
                Expect(!ReadAck(), "The target releases SDA for subsequent bytes after losing the ACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & RxReady, 0, "The target ignores data until the next START");

                bus.WriteDoubleWord(slaveAck, 0);
                bus.WriteDoubleWord(slaveControl, 1);
                Start();
                Equal(bus.ReadDoubleWord(slaveStatus) & repeatedStart, repeatedStart, "A repeated START resumes address matching");
                WriteBits(0x54);
                Expect(ReadAck(), "The recovered target acknowledges its address");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "SRADDR captures the recovered address");
                Stop();
                bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag);
                bus.WriteDoubleWord(slaveInterrupts, addressValid | RxReady | repeatedStart | StopFlag | ackRequested);

                bus.WriteDoubleWord(slaveControl, 1 | ackStall); // ACKSTALL also enables address and receive stretching.
                Start();
                WriteBits(0x54);
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                Expect(!SclHigh() && controller.SlaveIRQ.IsSet, "ACKSTALL holds SCL before the address ACK");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "Firmware reads the pending external address");
                Expect(!SclHigh(), "Reading SRADDR alone leaves the manual ACK stretched");
                bus.WriteDoubleWord(slaveAck, 0);
                Expect(SclHigh() && !SdaHigh(), "Writing SACK releases SCL with ACK already driven");
                portA.OnGPIO(3, false);
                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & StopFlag, StopFlag, "The external STOP remains observable after manual ACK");

                bus.WriteDoubleWord(slaveControl, 1 | transmitStall);
                Start();
                WriteBits(0x55);
                Expect(ReadAck(), "TXSTALL acknowledges the read address before waiting for data");
                bus.ReadDoubleWord(receivedAddress);
                portA.OnGPIO(3, true);
                Expect(!SclHigh(), "TXSTALL holds SCL while SDATA is empty");
                bus.WriteDoubleWord(slaveData, 0x80);
                Expect(SclHigh() && SdaHigh(), "Loading SDATA releases SCL with the first data bit ready");
                Equal(ReadByte(ack: false), 0x80, "The stretched read transmits all eight bits");
                Stop();

                const byte inFlight = 0xb3, discarded = 0x0c, replacement = 0x49;
                bus.WriteDoubleWord(slaveInterrupts, TxReady);
                bus.WriteDoubleWord(slaveData, inFlight);
                Start();
                WriteBits(0x55);
                Expect(ReadAck(), "The read address ACK loads the first transmit byte");
                bus.ReadDoubleWord(receivedAddress);
                Expect(controller.SlaveIRQ.IsSet, "TXIE requests the next byte while the first byte is shifting");
                bus.WriteDoubleWord(slaveData, discarded);
                Expect(!controller.SlaveIRQ.IsSet, "Preloading the next byte clears TXIF");
                byte shifted = 0;
                for(var bit = 0; bit < 8; bit++)
                {
                    portA.OnGPIO(3, true);
                    Expect(SclHigh(), "The shifting byte does not wait for the transmit buffer");
                    shifted = (byte)((shifted << 1) | (SdaHigh() ? 1 : 0));
                    portA.OnGPIO(3, false);
                    if(bit == 3)
                    {
                        bus.WriteDoubleWord(slaveControl, 1 | transmitStall | transmitReset);
                        Equal(bus.ReadDoubleWord(slaveControl), 1 | transmitStall, "TXRST preserves TXSTALL and SEN");
                        Expect(controller.SlaveIRQ.IsSet, "TXRST empties the queued byte and raises TXIF");
                    }
                }
                Equal(shifted, inFlight, "The transmit buffer reset preserves the byte already shifting on SDA");
                portA.OnGPIO(2, false);
                portA.OnGPIO(3, true);
                Expect(SclHigh(), "The controller can acknowledge the complete byte after TXRST");
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                Expect(!SclHigh(), "The first clock of the next byte stalls after TXRST discards the queued byte");
                bus.WriteDoubleWord(slaveData, replacement);
                Expect(SclHigh(), "Refilling SDATA releases the next read clock");
                Equal(ReadByte(ack: false), replacement, "The target transmits the replacement byte in the same read");
                Stop();
                bus.WriteDoubleWord(slaveInterrupts, addressValid | RxReady | repeatedStart | StopFlag | ackRequested);

                CheckLiveReceiveStall();

                bus.WriteDoubleWord(slaveStatus, StopFlag);
                Start();
                WriteBits(0x54);
                Expect(ReadAck(), "The target acknowledges its address before the receive buffer reset");
                WriteBits(0x34);
                Expect(ReadAck(), "The target acknowledges the byte buffered before reset");
                const byte postResetByte = 0xd6;
                portA.OnGPIO(2, true); // The next byte starts with a one on the stretched clock.
                portA.OnGPIO(3, true);
                Expect(!SclHigh(), "The receive buffer holds the first clock of the next byte low");
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | RxReady), addressValid | RxReady,
                    "The unread address and byte both have flags before RXRST");
                Expect(controller.SlaveIRQ.IsSet, "ADDRIE and RXIE signal both unread registers before reset");
                bus.WriteDoubleWord(slaveControl, 1 | receiveStall | receiveReset);
                Equal(bus.ReadDoubleWord(slaveControl), 1 | receiveStall, "RXRST leaves the target and RXSTALL enabled");
                Expect(SclHigh(), "Resetting the receive buffer releases SCL for the first data bit");
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | RxReady), addressValid,
                    "RXRST clears RXIF and preserves ADDRIF");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "RXRST preserves the pending SRADDR value");
                Expect(!controller.SlaveIRQ.IsSet, "Consuming the address clears the remaining IRQ");
                WriteBits(postResetByte, firstBit: 6);
                Expect(ReadAck(), "The target acknowledges the next byte in the same transfer");
                Expect(controller.SlaveIRQ.IsSet, "RXIE signals the first byte received after RXRST");
                Equal(bus.ReadDoubleWord(slaveData), postResetByte, "SDATA exposes the new byte after resetting the buffer");
                Stop();

                bus.WriteDoubleWord(slaveStatus, StopFlag | repeatedStart);
                bus.WriteDoubleWord(slaveAddress, 0x4a6); // 10-bit address 0x253.
                bus.WriteDoubleWord(slaveControl, 1 | (1u << 16));
                Start();
                WriteBits(0xf5);
                Expect(!ReadAck(), "A 10-bit read header requires a preceding complete address");
                Stop();
                Start();
                WriteBits(0xf4);
                Expect(ReadAck(), "A matching 10-bit prefix is acknowledged on SDA");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "The prefix alone does not publish a target address");
                WriteBits(0x53);
                Expect(ReadAck(), "The second address byte finishes the 10-bit match");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x84a6, "SRADDR preserves all ten address bits");
                Start();
                WriteBits(0xf5);
                bus.WriteDoubleWord(slaveData, 0xc6);
                Expect(ReadAck(), "The 10-bit read header reuses the matched address on repeated START");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x84a7, "The repeated 10-bit header publishes the read direction");
                bus.WriteDoubleWord(slaveData, 0x17);
                Equal(ReadByte(ack: true), 0xc6, "The first read byte accepts a controller ACK");
                Equal(ReadByte(ack: false), 0x17, "The second read byte accepts a controller NACK");
                Stop();

                Start();
                WriteBits(0xf4);
                Expect(ReadAck(), "The target acknowledges the write prefix again");
                WriteBits(0x53);
                Expect(ReadAck(), "The target is selected before an address change");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x84a6, "Read SRADDR before selecting another prefix");
                Start();
                WriteBits(0xf7);
                Expect(!ReadAck(), "A different read prefix is rejected");
                Start();
                WriteBits(0xf5);
                Expect(!ReadAck(), "A different intervening prefix invalidates the previously selected ten-bit address");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "A stale read prefix does not publish an address");
                Stop();

                bus.WriteDoubleWord(slaveControl, 1 | (1u << 16) | (1u << 5)); // 10-bit slot A, ACKSTALL.
                Start();
                WriteBits(0xf4);
                Expect(ReadAck(), "The target acknowledges the first address byte");
                WriteBits(0x53);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x84a6, "The full address is visible before its ACK bit");
                bus.WriteDoubleWord(slaveAck, 1);
                Expect(!ReadAck(), "Firmware sends NACK on the second address byte");
                Equal(bus.ReadDoubleWord(slaveStatus) & masterActive, 0, "the rejected pin target leaves the transfer inactive");
                bus.WriteDoubleWord(slaveAck, 0);
                Start();
                WriteBits(0xf5);
                Expect(!ReadAck(), "The matching read prefix cannot reuse a write address rejected at A2");
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | ackRequested), 0, "The rejected read header creates no address or ACK request");
                Stop();

                const uint rxDma = 1u << 28, txDma = 1u << 29, dmaChannel = 3, channelBit = 1u << (int)dmaChannel;
                const uint dmaRequestEnable = DmaBase + 0x18, dmaDone = DmaBase + 0x24;
                const uint addressStall = 1u << 4, targetMode = 1 | addressStall | receiveStall | transmitStall;
                const uint events = addressValid | repeatedStart | StopFlag;
                const uint targetErrors = arbitrationLost | (1u << 13);
                const uint receiveBuffer = Destination + 0x40, transmitBuffer = Destination + 0x44;
                const byte receiveGuard = 0x6d;
                var previousTargetInterrupts = bus.ReadDoubleWord(slaveInterrupts);
                bus.WriteDoubleWord(DmaClockControl, 3);
                bus.WriteDoubleWord(DmaClockControl, 1);
                bus.WriteByte(receiveBuffer + 1, receiveGuard);
                bus.WriteByte(transmitBuffer, 0x9e);
                bus.WriteByte(transmitBuffer + 1, 0x28);
                bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag | targetErrors);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveInterrupts, events | targetErrors);
                bus.WriteDoubleWord(slaveControl, targetMode | receiveReset | transmitReset);

                Start();
                WriteBits(0x54);
                BeginStalledAddressAck();
                Equal(bus.ReadDoubleWord(slaveStatus) & events, addressValid, "ADDRIE reports the write address before DMA setup");
                Expect(controller.SlaveIRQ.IsSet, "The SDK address handler can read SRADDR while SCL is stretched");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The handler consumes the write address before starting RX DMA");
                Expect(SclHigh() && !SdaHigh(), "The pin target acknowledges the write address after SRADDR is read");
                ConfigureByteDMA(dmaChannel, 44, slaveData, 0, receiveBuffer, 1, 2);
                bus.WriteDoubleWord(dmaRequestEnable, channelBit);
                bus.WriteDoubleWord(slaveControl, targetMode | rxDma);
                portA.OnGPIO(3, false);
                WriteBits(0xef);
                Expect(ReadAck(), "The pin target with DMA acknowledges the data");
                RunFor(1);
                Equal(bus.ReadByte(receiveBuffer), 0xef, "Target DMA copies the byte received through SDA to SRAM");
                Equal(bus.ReadDoubleWord(dmaDone) & channelBit, 0, "One byte leaves the two-byte receive descriptor incomplete");
                Expect(!controller.SlaveIRQ.IsSet, "DMA handles the received byte without a slave data interrupt");

                Start();
                Equal(bus.ReadDoubleWord(slaveStatus) & events, repeatedStart, "RSIE reports the repeated START before the next address");
                Expect(controller.SlaveIRQ.IsSet, "The SDK can end the incomplete RX transfer on the repeated START IRQ");
                // The SDK acknowledges RSIF before it stops the previous DMA channel.
                bus.WriteDoubleWord(slaveStatus, repeatedStart);
                bus.WriteDoubleWord(dmaRequestEnable, 0);
                bus.WriteDoubleWord(slaveControl, targetMode);
                Equal(bus.ReadDoubleWord(dmaDone) & channelBit, 0, "Ending RX on repeated START does not complete its descriptor");
                Equal(bus.ReadByte(receiveBuffer + 1), receiveGuard, "The incomplete RX transfer preserves the second byte's canary");
                Expect(!controller.SlaveIRQ.IsSet, "Acknowledging RSIF lowers the IRQ before the read address");

                WriteBits(0x55);
                BeginStalledAddressAck();
                Equal(bus.ReadDoubleWord(slaveStatus) & events, addressValid, "ADDRIE reports the new read address after RSIF is cleared");
                Expect(controller.SlaveIRQ.IsSet, "The read address raises its own slave IRQ");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The handler consumes the read address before starting TX DMA");
                Expect(SclHigh() && !SdaHigh(), "The pin target acknowledges the read address after SRADDR is read");
                portA.OnGPIO(3, false);
                portA.OnGPIO(3, true);
                Expect(!SclHigh(), "TXSTALL lets the address handler prepare the TX descriptor before the first bit");
                ConfigureByteDMA(dmaChannel, 45, transmitBuffer, 1, slaveData, 0, 2);
                bus.WriteDoubleWord(dmaRequestEnable, channelBit);
                bus.WriteDoubleWord(slaveControl, targetMode | txDma);
                Expect(SclHigh(), "Reusing the DMA channel for TX releases the stalled first data clock");
                Equal(ReadByte(ack: true), 0x9e, "Target DMA drives the first SRAM byte through SDA");
                Equal(ReadByte(ack: false), 0x28, "Target DMA refills SDATA for the next byte");
                Equal(bus.ReadDoubleWord(dmaDone) & channelBit, channelBit, "The reused channel completes the TX descriptor");
                Expect(!controller.SlaveIRQ.IsSet, "TX DMA leaves the slave IRQ idle before STOP");
                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & (events | targetErrors), StopFlag, "The terminating STOP raises only STOPIF");
                Expect(controller.SlaveIRQ.IsSet, "STOPIE reports the end of the DMA read");
                bus.WriteDoubleWord(slaveStatus, StopFlag);
                bus.WriteDoubleWord(dmaRequestEnable, 0);
                bus.WriteDoubleWord(slaveControl, targetMode);
                Expect(!controller.SlaveIRQ.IsSet, "Acknowledging STOPIF clears the final slave IRQ");
                Equal(bus.ReadByte(receiveBuffer + 1), receiveGuard, "The TX transfer leaves the old RX canary intact");
                bus.WriteDoubleWord(slaveInterrupts, previousTargetInterrupts);

                void BeginStalledAddressAck()
                {
                    portA.OnGPIO(3, false);
                    portA.OnGPIO(2, true);
                    portA.OnGPIO(3, true);
                    Expect(!SclHigh(), "ADRSTALL holds the address ACK clock until SRADDR is read");
                }

                const uint highSpeedEnable = 1u << 22;
                bus.WriteDoubleWord(slaveAddress, 0x08);
                bus.WriteDoubleWord(slaveControl, 1 | highSpeedEnable);
                edgeDelay = 2000; // F/S controller-code clocks.
                Start();
                WriteBits(0x08);
                Expect(!ReadAck(), "The reserved Hs controller code is NACKed even if it matches SADDR");
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "The Hs controller code does not publish an address");
                Stop();
                edgeDelay = 0;

                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveControl, 1);
                Start();
                WriteBits(0x0a);
                Expect(!ReadAck(), "A standard target releases SDA for the Hs controller code");
                Start();
                WriteBits(0x54);
                Expect(!ReadAck(), "A target with HSEN clear ignores the address in the Hs portion");
                Stop();
                Start();
                WriteBits(0x54);
                Expect(ReadAck(), "STOP restores normal address recognition after an Hs transfer");
                bus.ReadDoubleWord(receivedAddress);
                Stop();

                bus.WriteDoubleWord(slaveControl, 1 | highSpeedEnable | ackStall);
                edgeDelay = 2000;
                Start();
                WriteBits(0x0a);
                Expect(!ReadAck(), "An Hs target releases SDA for the Hs controller code");
                edgeDelay = 200; // Legal Hs clock phases also let pad inputs qualify before sampling.
                Start();
                WriteBits(0x54);
                Expect(ReadAck(), "An Hs target acknowledges the address before stretching SCL");
                Equal(bus.ReadDoubleWord(slaveStatus) & (addressValid | ackRequested), addressValid,
                    "The Hs address is visible to firmware without a manual ACK request");
                SetPin(3, true);
                Expect(!SclHigh(), "The Hs address stall holds SCL after the ninth clock");
                SetPin(3, false);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "Reading SRADDR clears the Hs address stall");
                WriteBits(0x5a);
                Expect(ReadAck(), "The Hs target acknowledges data before stretching SCL");
                SetPin(3, true);
                Expect(!SclHigh(), "The Hs receive stall holds SCL after the ninth clock");
                SetPin(3, false);
                Equal(bus.ReadDoubleWord(slaveData), 0x5a, "SDATA receives the Hs data byte");

                Start();
                WriteBits(0x55);
                Expect(ReadAck(), "A repeated START keeps Hs active for a read address");
                SetPin(3, true);
                Expect(!SclHigh(), "The Hs read address stalls before the first data bit");
                SetPin(3, false);
                bus.WriteDoubleWord(slaveData, 0x69);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "SRADDR reports the Hs read direction");
                Equal(ReadByte(ack: false), 0x69, "The Hs reply is transmitted on SDA");
                Stop();
                edgeDelay = 0;

                Start();
                WriteBits(0x54);
                portA.OnGPIO(3, false);
                portA.OnGPIO(2, true);
                portA.OnGPIO(3, true);
                Expect(!SclHigh(), "The next standard transfer stretches before ACK again");
                Equal(bus.ReadDoubleWord(slaveStatus) & ackRequested, ackRequested, "Standard mode requests the manual ACK again");
                bus.ReadDoubleWord(receivedAddress);
                bus.WriteDoubleWord(slaveAck, 0);
                Stop();

                void CheckLiveReceiveStall()
                {
                    const byte pendingByte = 0x12, nextByte = 0xb7;
                    bus.WriteDoubleWord(slaveStatus, StopFlag);
                    bus.WriteDoubleWord(slaveControl, 1);
                    Start();
                    WriteBits(0x54);
                    Expect(ReadAck(), "The target acknowledges its write address");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The target publishes the write address");
                    WriteBits(pendingByte);
                    Expect(ReadAck(), "The first byte is acknowledged with RXSTALL clear");
                    Expect(!controller.TargetPadClockLow, "The target releases SCL with RXSTALL clear and SDATA full");

                    bus.WriteDoubleWord(slaveControl, 1 | receiveStall);
                    SetPin(3, true); // The next byte starts with SDA released for its first bit.
                    Expect(!SclHigh(), "Enabling RXSTALL with SDATA full stretches the next SCL edge");
                    Equal(bus.ReadDoubleWord(slaveData), pendingByte, "Reading the original byte drains SDATA");
                    Expect(SclHigh(), "Reading SDATA releases the clock for the first bit");
                    WriteBits(nextByte, firstBit: 6);
                    Expect(ReadAck(), "The target acknowledges the next byte after stretching");
                    Equal(bus.ReadDoubleWord(slaveData), nextByte, "The target preserves the first bit of the resumed byte");
                    Stop();
                    Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), StopFlag, "The resumed transfer ends with STOP");
                }
            }

            public void CheckTargetReleaseAfterReset(YuntuGPIO portA)
            {
                const uint slaveControl = Base + 0x100, slaveStatus = Base + 0x10c, slaveData = Base + 0x114;
                const uint slaveAddress = Base + 0x11c, receivedAddress = Base + 0x120, addressValid = 1u << 3;
                const uint gpioClock = 0x4007d044, gpioInput = 0x40011010;
                const uint transmitStall = 1u << 7, busClockOnly = 1, targetAddress = 0x54;
                const int sda = 2, scl = 3;
                var gpioClockBefore = bus.ReadDoubleWord(gpioClock);
                bus.WriteDoubleWord(gpioClock, (gpioClockBefore | 1u) & ~2u);
                ResetTarget(transmitStall);
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);
                bus.WriteDoubleWord(0x40012008, 3u << 8);
                bus.WriteDoubleWord(0x4001200c, 3u << 8);

                portA.OnGPIO(sda, false);
                for(var bit = 7; bit >= 0; bit--)
                {
                    ClockBit(((targetAddress | 1) & (1u << bit)) != 0);
                }
                Expect(ReadAck(), "The original read address is acknowledged");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The original read address reached the target");
                portA.OnGPIO(scl, true);
                Expect(controller.TargetPadClockLow && !PadHigh(scl), "TXSTALL holds SCL until SDATA is written");

                var restarted = false;
                controller.TargetPadDriveChanged += RestartOnRelease;
                try
                {
                    bus.WriteDoubleWord(slaveData, 0x80);
                    Expect(restarted && PadHigh(scl) && !PadHigh(sda), "The old SCL release is followed by a new START");
                    Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "No new address is available at START");
                    for(var bit = 7; bit > 0; bit--)
                    {
                        ClockBit((targetAddress & (1u << bit)) != 0);
                    }
                    Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "Seven new SCL edges do not complete the address");
                    ClockBit(false);
                    Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, addressValid,
                        "Eight fresh SCL edges decode the replacement address");
                    Expect(ReadAck(), "The replacement address is acknowledged on its own ninth clock");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The replacement target reports the new write address");
                }
                finally
                {
                    controller.TargetPadDriveChanged -= RestartOnRelease;
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(ClockControl, I2CClock);
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    bus.WriteDoubleWord(gpioClock, gpioClockBefore);
                }

                bool PadHigh(int pin) => (bus.ReadDoubleWord(gpioInput) & (1u << pin)) != 0;

                void ResetTarget(uint options)
                {
                    bus.WriteDoubleWord(ClockControl, busClockOnly | 2);
                    bus.WriteDoubleWord(ClockControl, busClockOnly);
                    bus.WriteDoubleWord(slaveAddress, targetAddress);
                    bus.WriteDoubleWord(slaveControl, 1 | options);
                }

                void ClockBit(bool high)
                {
                    portA.OnGPIO(scl, false);
                    portA.OnGPIO(sda, high);
                    portA.OnGPIO(scl, true);
                }

                bool ReadAck()
                {
                    ClockBit(true);
                    Expect(PadHigh(scl), "The ACK is sampled with SCL high");
                    var acknowledged = !PadHigh(sda);
                    portA.OnGPIO(scl, false);
                    return acknowledged;
                }

                void RestartOnRelease()
                {
                    if(restarted || controller.TargetPadClockLow) return;
                    restarted = true;
                    ResetTarget(0);
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(sda, false);
                }
            }

            public void CheckTargetFilterWriteProtection(YuntuGPIO portA)
            {
                const uint slaveControl = Base + 0x100, slaveFilter = Base + 0x108, slaveStatus = Base + 0x10c;
                const uint sircDividedByTwo = 0x10201, targetEnable = 1, filterEnable = 1u << 2, receiveStall = 1u << 6;
                const uint sdaMux = 0x40012008, sclMux = 0x4001200c, i2cAltWithPullUp = (3u << 8) | 3;
                const int sda = 2, scl = 3;
                var previousSdaMux = bus.ReadDoubleWord(sdaMux);
                var previousSclMux = bus.ReadDoubleWord(sclMux);
                bus.WriteDoubleWord(ClockControl, sircDividedByTwo | 2);
                bus.WriteDoubleWord(ClockControl, sircDividedByTwo);
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);
                bus.WriteDoubleWord(sdaMux, i2cAltWithPullUp);
                bus.WriteDoubleWord(sclMux, i2cAltWithPullUp);

                try
                {
                    bus.WriteDoubleWord(slaveFilter, 2u << 16);
                    bus.WriteDoubleWord(slaveControl, targetEnable | filterEnable);
                    bus.WriteDoubleWord(slaveControl, targetEnable | receiveStall);
                    Equal(bus.ReadDoubleWord(slaveControl), targetEnable | filterEnable | receiveStall,
                        "A live RXSTALL write preserves the enabled target filter");
                    portA.OnGPIO(sda, false);
                    RunForNanoseconds(300); // A pulse shorter than two cycles of the 6 MHz function clock.
                    Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0, "The active filter rejects a short SDA pulse");
                    portA.OnGPIO(sda, true);

                    bus.WriteDoubleWord(slaveControl, 0);
                    bus.WriteDoubleWord(slaveControl, targetEnable);
                    bus.WriteDoubleWord(slaveControl, targetEnable | filterEnable);
                    Equal(bus.ReadDoubleWord(slaveControl), targetEnable, "A live write also preserves the disabled target filter");
                    portA.OnGPIO(sda, false);
                    Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "The unfiltered target recognizes START immediately");
                    portA.OnGPIO(sda, true);
                }
                finally
                {
                    bus.WriteDoubleWord(ClockControl, sircDividedByTwo | 2);
                    bus.WriteDoubleWord(sdaMux, previousSdaMux);
                    bus.WriteDoubleWord(sclMux, previousSclMux);
                }
            }

            public void CheckExternalTargetTiming(YuntuGPIO portA)
            {
                const uint sircDividedByTwo = 0x10201, gpioInput = 0x40011010;
                const uint slaveControl = Base + 0x100, slaveTiming = Base + 0x104, slaveFilter = Base + 0x108;
                const uint slaveStatus = Base + 0x10c, slaveData = Base + 0x114, slaveAck = Base + 0x118;
                const uint slaveAddress = Base + 0x11c, receivedAddress = Base + 0x120;
                const uint targetEnable = 1, filterEnable = 1 << 2, ackStall = 1 << 5, highSpeedEnable = 1 << 22;
                const uint addressValid = 1u << 3, repeatedStart = 1u << 5;
                const ulong hsLow = 200, hsHigh = 95; // Clock near the 3.4 Mbit/s limit.
                bool SdaHigh() => (bus.ReadDoubleWord(gpioInput) & (1u << 2)) != 0;
                bool SclHigh() => (bus.ReadDoubleWord(gpioInput) & (1u << 3)) != 0;

                void SendByte(byte value, bool leaveClockHigh = false)
                {
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        portA.OnGPIO(3, false);
                        portA.OnGPIO(2, (value & (1 << bit)) != 0);
                        RunFor(2);
                        portA.OnGPIO(3, true);
                        RunFor(2);
                    }
                    if(!leaveClockHigh)
                    {
                        portA.OnGPIO(3, false);
                        portA.OnGPIO(2, true);
                    }
                }

                void Spike(int pin, bool high, ulong duration)
                {
                    portA.OnGPIO(pin, high);
                    RunForNanoseconds(duration);
                    portA.OnGPIO(pin, !high);
                }

                void SendHighSpeedByte(byte value, bool injectSpikes = false)
                {
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        portA.OnGPIO(3, false);
                        RunForNanoseconds(20);
                        portA.OnGPIO(2, (value & (1 << bit)) != 0);
                        if(injectSpikes && bit == 6)
                        {
                            RunForNanoseconds(20);
                            Spike(3, true, 10);
                            RunForNanoseconds(hsLow - 50);
                        }
                        else
                        {
                            RunForNanoseconds(hsLow - 20);
                        }
                        portA.OnGPIO(3, true);
                        if(injectSpikes && bit == 7)
                        {
                            RunForNanoseconds(20);
                            Expect(SclHigh() && SdaHigh(), "The first Hs payload bit is high before the SDA spikes");
                            foreach(var duration in new[] { 5ul, 10ul })
                            {
                                Spike(2, false, duration);
                                RunForNanoseconds(15);
                                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | repeatedStart | StopFlag), BusBusy,
                                    $"Hs filters a {duration} ns SDA spike without observing a START or STOP");
                            }
                            RunForNanoseconds(hsHigh - 65);
                        }
                        else
                        {
                            RunForNanoseconds(hsHigh);
                        }
                    }
                    portA.OnGPIO(3, false);
                    RunForNanoseconds(20);
                    portA.OnGPIO(2, true);
                    RunForNanoseconds(hsLow - 20);
                }

                void SendAddress(byte address)
                {
                    portA.OnGPIO(2, false);
                    RunFor(2);
                    SendByte(address);
                }

                void FinishHighSpeedWriteAddress()
                {
                    RunFor(2);
                    portA.OnGPIO(3, true);
                    RunFor(2);
                    Expect(SdaHigh(), "The Hs code sent at F/S speed receives NACK");
                    portA.OnGPIO(3, false);
                    RunFor(2);
                    portA.OnGPIO(3, true);
                    RunFor(2);
                    portA.OnGPIO(2, false);
                    RunForNanoseconds(200);
                    SendHighSpeedByte(0x54);
                    Expect(!SdaHigh(), "Once in Hs, short SCL and SDA intervals pass and the ACK has no standard-mode delay");
                    portA.OnGPIO(3, true);
                    RunForNanoseconds(hsHigh);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The Hs target receives the address through the pin filters");
                }

                void Stop()
                {
                    portA.OnGPIO(3, false);
                    portA.OnGPIO(2, false);
                    RunFor(2);
                    portA.OnGPIO(3, true);
                    RunFor(2);
                    portA.OnGPIO(2, true);
                    RunFor(2);
                }

                bus.WriteDoubleWord(ClockControl, sircDividedByTwo | 2);
                bus.WriteDoubleWord(ClockControl, sircDividedByTwo);
                bus.WriteDoubleWord(slaveAddress, 0x54);
                bus.WriteDoubleWord(slaveFilter, (2u << 24) | (2u << 16));
                bus.WriteDoubleWord(slaveTiming, (3u << 8) | 3u);
                bus.WriteDoubleWord(slaveControl, targetEnable | filterEnable);
                bus.WriteDoubleWord(Control, 1);
                portA.OnGPIO(2, false);
                RunForNanoseconds(250);
                bus.WriteDoubleWord(Control, 0);
                RunForNanoseconds(249);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0, "The slave filter has one nanosecond left after clearing MEN");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "Clearing MEN preserves the filtered slave START");
                RunForNanoseconds(1500);
                SendByte(0x55);
                bus.WriteDoubleWord(slaveData, 0xb0);
                RunForNanoseconds(1333);
                Expect(SdaHigh(), "SDA is released one ns before the eight-cycle SCLKCFG.VALID deadline");
                RunForNanoseconds(1);
                Expect(!SdaHigh(), "The target drives ACK at 1334 ns with a 6 MHz functional clock");
                portA.OnGPIO(3, true);
                RunFor(2);
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8055, "The delayed ACK preserves the accepted read address");
                portA.OnGPIO(3, false);
                RunForNanoseconds(1333);
                Expect(!SdaHigh(), "The address ACK holds until the first transmit bit is ready");
                RunForNanoseconds(1);
                Expect(SdaHigh(), "The first transmit bit uses SCLKCFG.VALID");
                byte received = 0;
                for(var bit = 0; bit < 8; bit++)
                {
                    portA.OnGPIO(3, true);
                    RunFor(2);
                    received = (byte)((received << 1) | (SdaHigh() ? 1 : 0));
                    portA.OnGPIO(3, false);
                    RunFor(2);
                }
                Equal(received, 0xb0, "The delayed SDA transitions preserve all transmit bits");
                Expect(SdaHigh(), "SDA is released for the controller NACK");
                portA.OnGPIO(3, true);
                RunFor(2);
                Stop();

                bus.WriteDoubleWord(slaveControl, targetEnable | filterEnable | ackStall);
                SendAddress(0x54);
                RunFor(2);
                portA.OnGPIO(3, true);
                RunFor(2);
                Expect(!SclHigh() && SdaHigh(), "The target stretches SCL while waiting for manual ACK");
                Equal(bus.ReadDoubleWord(receivedAddress), 0x8054, "The firmware drains the stretched address");
                bus.WriteDoubleWord(slaveAck, 0);
                Expect(!SclHigh() && !SdaHigh(), "SDA is driven before SCLKCFG.HOLD releases SCL");
                RunForNanoseconds(500);
                bus.WriteDoubleWord(ClockControl, sircDividedByTwo & ~1u);
                RunFor(5);
                Expect(!SclHigh(), "The clock gate pauses an in-progress target hold");
                bus.WriteDoubleWord(ClockControl, sircDividedByTwo);
                RunForNanoseconds(499);
                Expect(!SclHigh(), "SCL remains low one ns before the six-cycle hold expires");
                RunForNanoseconds(1);
                Expect(SclHigh() && !SdaHigh(), "SCL releases after 1 us of functional clock with ACK still driven");

                RunForNanoseconds(100); // FLTSCL=2 rejects high pulses up to two 6 MHz cycles.
                portA.OnGPIO(3, false);
                Expect(!SclHigh(), "The controller ends the short SCL pulse after the stretch releases");
                RunFor(2);
                Expect(!SdaHigh(), "The filtered SCL pulse after stretching does not consume the pending ACK");

                portA.OnGPIO(3, true);
                RunFor(2);
                Expect(SclHigh() && !SdaHigh(), "The qualified ninth clock still presents the address ACK");
                portA.OnGPIO(3, false);
                RunForNanoseconds(1333);
                Expect(!SdaHigh(), "The qualified falling edge holds ACK until the next data valid deadline");
                RunForNanoseconds(1);
                Expect(SdaHigh(), "The target releases ACK after the full qualified clock");
                Stop();

                bus.WriteDoubleWord(slaveControl, targetEnable | filterEnable | highSpeedEnable);
                portA.OnGPIO(2, false);
                RunFor(2);
                SendByte(0x09, leaveClockHigh: true);
                Expect(SclHigh() && SdaHigh(), "The last bit of the Hs controller code holds SCL and SDA high before NACK");
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "The Hs controller code keeps the standard-mode bus busy");
                portA.OnGPIO(2, false);
                RunForNanoseconds(100); // FLTSDA=2 rejects pulses up to two 6 MHz cycles.
                portA.OnGPIO(2, true);
                RunForNanoseconds(500);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "The SDA pulse before the Hs controller-code NACK is filtered");
                portA.OnGPIO(3, false);
                FinishHighSpeedWriteAddress();
                bus.WriteDoubleWord(slaveStatus, repeatedStart | StopFlag);
                SendHighSpeedByte(0xa5, injectSpikes: true);
                Expect(!SdaHigh(), "The Hs target acknowledges the payload after rejecting the SCL spike");
                portA.OnGPIO(3, true);
                RunForNanoseconds(hsHigh);
                Equal(bus.ReadDoubleWord(slaveData), 0xa5, "The Hs target receives every payload bit after the spikes");

                portA.OnGPIO(3, false);
                portA.OnGPIO(2, false);
                RunForNanoseconds(hsLow);
                // The two releases have the same virtual timestamp and filter deadline.
                portA.OnGPIO(3, true);
                portA.OnGPIO(2, true);
                RunForNanoseconds(11);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), BusBusy,
                    "Simultaneous qualified Hs SCL and SDA release does not signal STOP");

                Stop();
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | StopFlag), StopFlag, "A valid Hs STOP releases the bus");
                portA.OnGPIO(2, false);
                RunForNanoseconds(499);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, 0, "STOP restores the standard SDA filter one ns before qualification");
                RunForNanoseconds(1);
                Equal(bus.ReadDoubleWord(slaveStatus) & BusBusy, BusBusy, "A standard START is visible after three functional cycles");
                Stop();

                SendAddress(0x08);
                FinishHighSpeedWriteAddress();
                portA.OnGPIO(3, false);
                RunForNanoseconds(hsLow);
                portA.OnGPIO(3, true);
                RunForNanoseconds(20);
                Expect(SclHigh() && SdaHigh(), "The active Hs write leaves both pins high before the SDA pulse");

                portA.OnGPIO(2, false);
                RunForNanoseconds(5);
                bus.WriteDoubleWord(slaveControl, filterEnable | highSpeedEnable);
                RunForNanoseconds(1);
                bus.WriteDoubleWord(slaveControl, targetEnable | filterEnable | highSpeedEnable);
                RunForNanoseconds(34);
                portA.OnGPIO(3, false);
                RunForNanoseconds(60);
                portA.OnGPIO(2, true); // The new F/S session must reject this 100 ns SDA pulse.
                RunFor(2);

                SendByte(0x54); // A byte without a START cannot select the re-enabled target.
                RunFor(2);
                Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, "An old Hs filter deadline cannot create START after SEN is re-enabled");
                Expect(SdaHigh(), "The target leaves SDA released for the byte without START");
                Stop();
            }

            public void CheckGuestBusClockAccess(IMachine machine)
            {
                const uint vectors = 0x20000000, entry = 0x20000100, handler = 0x20000200, results = 0x20000300;
                const uint stack = 0x20001000, busFaultVector = 5, busFaultEnable = 1 << 17;
                const uint shcsr = 0xe000ed24, cfsr = 0xe000ed28;
                const uint initialTiming = 0x03040102, unread = 0xa5, payload = 0x5a;
                var cpu = (CortexM)machine["sysbus.cpu"];
                controller.Reset();
                bus.WriteDoubleWord(ClockControl, 1); // CLKEN with SRCSEL=0.
                bus.WriteDoubleWord(Timing, initialTiming);
                bus.WriteDoubleWord(ClockControl, 0);
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 4 * busFaultVector, handler | 1);
                bus.WriteDoubleWord(results, 0);

                cpu.AssembleBlock(entry, $@"
ldr r0, ={shcsr}
ldr r1, ={busFaultEnable}
str r1, [r0]
ldr r0, ={Timing}
ldr r2, ={results}
ldr r3, ={Data}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{payload}
strb.n r1, [r3]
movs r1, #{unread}
ldrb.n r1, [r0]
str r1, [r2, #64]
ldr r4, ={ClockControl}
movs r1, #1
str r1, [r4]
ldr r1, [r0]
str r1, [r2, #8]
ldr r0, ={TxFifo}
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{payload}
strb r1, [r3]
wfi
b .");
                // The faulting instructions are 16-bit. Record each fault before advancing the stacked PC.
                cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #4
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r2, ={cfsr}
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
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                try
                {
                    RunFor(1000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Equal(bus.ReadDoubleWord(results), 3, "Closed IPC35 bus gate faults on I2C0 MCLKCFG word and byte reads and MDATA byte write");
                CheckFault(results + 16, Timing, "MCLKCFG word load");
                CheckFault(results + 32, Data, "MDATA byte store");
                CheckFault(results + 48, Timing, "MCLKCFG byte load");
                Equal(bus.ReadDoubleWord(results + 4), unread, "A faulting I2C0 word load preserves its destination register");
                Equal(bus.ReadDoubleWord(results + 64), unread, "A faulting I2C0 byte load preserves its destination register");
                Equal(bus.ReadDoubleWord(results + 8), initialTiming, "MCLKCFG remains accessible with CLKEN alone");
                Equal((bus.ReadDoubleWord(results + 12) >> 8) & 7, 0, "The faulting MDATA byte store does not enqueue data");
                Equal(TxCount, 1, "An MDATA byte store enqueues data with CLKEN alone");

                void CheckFault(uint record, uint address, string access)
                {
                    Equal(bus.ReadDoubleWord(record), busFaultVector, $"{access} takes BusFault");
                    Equal(bus.ReadDoubleWord(record + 4) & 0xff00, 0x8200, $"{access} records a precise addressed BusFault");
                    Equal(bus.ReadDoubleWord(record + 8), address, $"{access} records the original guest address in BFAR");
                }
            }

            public void CheckGuestReceiveResume(IMachine machine)
            {
                const uint vectors = 0x20000000, entry = 0x20000400, results = 0x20000600, stack = 0x20001000;
                const uint matchValue = 0x00560012, timeoutFlag = 1u << 8, timeoutUnits = 3;
                const uint matchRegister = Base + 0x20;
                const uint cpuMips = 10, instructionsBeforeRead = 41;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                target.Reset();
                Configure();
                bus.WriteDoubleWord(matchRegister, matchValue);
                bus.WriteDoubleWord(Timeout, timeoutUnits);
                bus.WriteDoubleWord(RxFifo, 3);
                bus.WriteDoubleWord(Interrupts, timeoutFlag | RxReady);
                Command(0x1a1);
                Command(0x404); // The full FIFO stalls the fifth byte.
                Command(0x200);
                RunFor(514); // Address, four data bytes, and 64 µs of SCL low.
                Equal(RxCount, 4, "The receive FIFO is full before the guest load");
                Equal(bus.ReadDoubleWord(Status) & (timeoutFlag | RxReady), timeoutFlag | RxReady, "The stalled receive raises TOIF and RXIF");
                Expect(controller.MasterIRQ.IsSet, "The stalled receive asserts the master IRQ");

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{Data & 0xffff}
movt r0, #{Data >> 16}
movw r4, #{results & 0xffff}
movt r4, #{results >> 16}
.rept {instructionsBeforeRead - 4}
nop
.endr
ldmia.w r0!, {{r1-r3}}
str r1, [r4]
str r2, [r4, #4]
str r3, [r4, #8]
str r0, [r4, #12]
ldr r5, ={RxFifo}
ldr r5, [r5]
str r5, [r4, #16]
wfi
b .");

                ulong? start = null, release = null, refill = null;
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start ??= machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordIRQ(bool asserted)
                {
                    var now = machine.ClockSource.CurrentValue.Ticks;
                    if(asserted)
                    {
                        refill ??= now;
                    }
                    else
                    {
                        release ??= now;
                    }
                }

                cpu.AddHook(entry, RecordStart);
                controller.MasterIRQ.AddStateChangedHook(RecordIRQ);
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(150);
                }
                finally
                {
                    cpu.IsHalted = true;
                    controller.MasterIRQ.RemoveStateChangedHook(RecordIRQ);
                    cpu.RemoveHook(entry, RecordStart);
                }

                Equal(bus.ReadDoubleWord(results), 0, "The LDMIA reads the oldest MDATA byte");
                Equal(bus.ReadDoubleWord(results + 4), matchValue, "The LDMIA also loads MATCH");
                Equal(bus.ReadDoubleWord(results + 8), timeoutUnits, "The LDMIA also loads TOCFG");
                Equal(bus.ReadDoubleWord(results + 12), Data + 12, "The LDMIA writes back after three words");
                Equal((bus.ReadDoubleWord(results + 16) >> 8) & 7, 3, "The LDMIA removes exactly one receive byte");
                var releaseDelay = release - start;
                var expectedDelay = 1000 * instructionsBeforeRead / cpuMips;
                Expect(releaseDelay == expectedDelay,
                    $"The MDATA load releases SCL at its instruction boundary, expected {expectedDelay} ns after entry, got {releaseDelay} ns");
                Expect(refill - release == 90_000, "The pending byte reaches the FIFO exactly 90 µs after the guest MDATA load");
                Equal(RxCount, 4, "The pending byte refills the receive FIFO");
                for(var expected = 1u; expected <= 4; expected++)
                {
                    Equal(bus.ReadDoubleWord(Data), expected, "The receive FIFO keeps its order after the guest load");
                }
            }

            public void CheckGuestStartCommand(IMachine machine, YuntuGPIO portA)
                => CheckGuestPinStartTiming(machine, portA, recoverNack: false);

            public void CheckGuestNackRecovery(IMachine machine, YuntuGPIO portA)
                => CheckGuestPinStartTiming(machine, portA, recoverNack: true);

            private void CheckGuestPinStartTiming(IMachine machine, YuntuGPIO portA, bool recoverNack)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                CheckGuestPinStartTiming(machine, cpu, portA, recoverNack, useBoundary: true);
                CheckGuestPinStartTiming(machine, cpu, portA, recoverNack, useBoundary: false);
            }

            private void CheckGuestPinStartTiming(IMachine machine, YuntuCortexM cpu, YuntuGPIO portA, bool recoverNack, bool useBoundary)
            {
                const uint vectors = 0x20000000, entry = 0x20000700, results = 0x20000800, stack = 0x20001000;
                const uint i2c = 0x40025000, ipc = ClockControl + 8, sircDividedBySix = 0x50201;
                const uint sdaMux = 0x40012018, sclMux = 0x4001201c, i2cFunctionWithPullUp = (5u << 8) | 3;
                const uint data = i2c + 0x1c, startAddress = 0x1a0, cpuMips = 10, instructionsBeforeWrite = 41;
                const uint status = i2c + 0x0c, txFifo = i2c + 0x14;
                const uint transferFlags = BusBusy | Nack | StopFlag;
                const int sda = 6, scl = 7;
                const uint gpioClock = 0x4007d044, gpioInput = 0x40011010, sclHigh = 1u << scl, bothHigh = (1u << sda) | sclHigh;
                var master = (YuntuI2C)machine["sysbus.i2c2"];
                var (writeRegister, writeValue, operation) = recoverNack
                    ? (status, Nack | StopFlag, "NACKIF W1C")
                    : (data, startAddress, "MDATA store");
                var lastPrefixInstruction = useBoundary ? "b.n write_register" : "nop";
                var savedGpioClock = bus.ReadDoubleWord(gpioClock);
                uint ReadPads() => bus.ReadDoubleWord(gpioInput) & bothHigh;

                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(gpioClock, (savedGpioClock | 1) & ~2u);
                bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                bus.WriteDoubleWord(ipc, sircDividedBySix);
                portA.ReleaseExternalInput(sda);
                portA.ReleaseExternalInput(scl);
                bus.WriteDoubleWord(sdaMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(sclMux, i2cFunctionWithPullUp);
                bus.WriteDoubleWord(i2c + 4, 0x03040102);
                bus.WriteDoubleWord(i2c + 8, 1); // 1 MHz divided functional clock.
                bus.WriteDoubleWord(i2c, 1);
                Equal(ReadPads(), bothHigh, "The selected I2C2 pins idle high before the guest command");

                if(recoverNack)
                {
                    bus.WriteDoubleWord(data, startAddress);
                    bus.WriteDoubleWord(data, startAddress);
                    RunFor(120);
                    Equal(bus.ReadDoubleWord(status) & transferFlags, Nack | StopFlag,
                        "The first unanswered address completes its automatic STOP before the guest runs");
                    Equal((bus.ReadDoubleWord(txFifo) >> 8) & 7, 1, "NACKIF leaves one queued START on the idle bus");
                    Equal(ReadPads(), bothHigh, "Both I2C2 lines are high while the queued START waits for NACKIF W1C");
                }

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(results, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{writeRegister & 0xffff}
movt r0, #{writeRegister >> 16}
movw r1, #{writeValue}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
write_register:
str r1, [r0]
ldr r2, ={results}
str r1, [r2]
wfi
b .");

                ulong? entryTime = null, startTime = null, firstSclFall = null;
                uint? startPads = null;
                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordPins()
                {
                    var now = machine.ClockSource.CurrentValue.Ticks;
                    var levels = ReadPads();
                    startPads ??= levels;
                    if(levels == sclHigh)
                    {
                        startTime ??= now;
                    }
                    else if((levels & sclHigh) == 0)
                    {
                        firstSclFall ??= now;
                    }
                }

                cpu.AddHook(entry, RecordEntry);
                master.MasterPadDriveChanged += RecordPins;
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(120);

                    Expect(entryTime.HasValue, "The CPU reaches the guest START routine");
                    Equal(bus.ReadDoubleWord(results), writeValue, $"The CPU returns from the {operation} instruction");
                    Equal(bus.ReadDoubleWord(status) & transferFlags, Nack | StopFlag,
                        "The unanswered guest START completes with NACK and automatic STOP");
                    Equal((bus.ReadDoubleWord(txFifo) >> 8) & 7, 0, "The guest START command leaves the TX FIFO empty");
                    Expect(startPads == sclHigh && startTime.HasValue && firstSclFall.HasValue,
                        $"The START drives SDA low before SCL, first PDIR sample 0x{startPads:x}");
                    var startDelay = startTime - entryTime;
                    var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                    Expect(startDelay == expectedDelay,
                        $"The {operation} starts I2C at its instruction boundary, expected {expectedDelay} ns after entry, got {startDelay} ns");
                    Expect(firstSclFall - startTime == 3000, "SCL falls after the programmed 3 µs START hold");
                }
                finally
                {
                    cpu.IsHalted = true;
                    master.MasterPadDriveChanged -= RecordPins;
                    cpu.RemoveHook(entry, RecordEntry);
                    bus.WriteDoubleWord(ipc, sircDividedBySix | 2);
                    bus.WriteDoubleWord(sdaMux, 0);
                    bus.WriteDoubleWord(sclMux, 0);
                    bus.WriteDoubleWord(gpioClock, savedGpioClock);
                }
            }

            public void CheckGuestSclLowTimeoutSetup(IMachine machine, YuntuGPIO portA, bool programTimeout = false)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint systemClock = 0x4007c000, fircClock = 0x101;
                    const uint sclMux = 0x4001200c, controlToStatus = Status - Control;
                    const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20000600;
                    const uint enableSdaDetection = 1u << 15, timeoutFlag = 1u << 8;
                    const ulong timeoutDuration = 2667; // 256 functional cycles at 96 MHz.
                    const ulong earliestTimeout = 4100 + timeoutDuration, latestTimeout = 4200 + timeoutDuration;
                    const int sclPin = 3;
                    var writeOffset = programTimeout ? Timeout - Control : 0;
                    var register = programTimeout ? "TOCFG" : "MEN";
                    var previousClock = bus.ReadDoubleWord(systemClock);
                    var previousMux = bus.ReadDoubleWord(sclMux);
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(systemClock, 0); // FIRC is the system and I2C source.
                    RunFor(3);
                    bus.WriteDoubleWord(ClockControl, fircClock | 2);
                    bus.WriteDoubleWord(ClockControl, fircClock);
                    portA.OnGPIO(sclPin, false);
                    bus.WriteDoubleWord(sclMux, 3u << 8);
                    if(programTimeout)
                    {
                        bus.WriteDoubleWord(Control, 1);
                    }
                    else
                    {
                        bus.WriteDoubleWord(Timeout, enableSdaDetection | 1);
                    }
                    bus.WriteDoubleWord(Interrupts, timeoutFlag);
                    RunFor(5);
                    Equal(bus.ReadDoubleWord(Status) & timeoutFlag, 0, $"A held SCL cannot time out before {register} is set");

                    bus.WriteDoubleWord(vectors, 0x20001000);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    bus.WriteDoubleWord(observations, uint.MaxValue);
                    bus.WriteDoubleWord(observations + 4, uint.MaxValue);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = 10;
                    var lastPrefixInstruction = useBoundary ? "b.n arm_timeout" : "nop";
                    var afterStore = useBoundary ? "b.n sample_status" : "nop";
                    cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, ={Control}
ldr r2, ={observations}
movs r1, #1
.rept 36
nop
.endr
{lastPrefixInstruction}
arm_timeout:
str r1, [r0, #{writeOffset}]
{afterStore}
sample_status:
.rept 15
nop
.endr
ldr r3, [r0, #{controlToStatus}]
str r3, [r2]
.rept 16
nop
.endr
ldr r3, [r0, #{controlToStatus}]
str r3, [r2, #4]
b .");

                    ulong? entryTime = null, timeoutTime = null;
                    cpu.AddHook(entry, RecordEntry);
                    controller.MasterIRQ.AddStateChangedHook(RecordTimeout);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(15);
                        Equal(bus.ReadDoubleWord(observations) & (BusBusy | timeoutFlag), BusBusy,
                            "The guest sees BUSY with TOIF clear before the SCL-low timeout");
                        Equal(bus.ReadDoubleWord(observations + 4) & (BusBusy | timeoutFlag), BusBusy | timeoutFlag,
                            $"The guest sees TOIF after the SCL-low timeout scheduled by {register}");
                        var timeoutDelay = timeoutTime - entryTime;
                        Expect(timeoutDelay is >= earliestTimeout and <= latestTimeout,
                            $"TOIE raises IRQ 256 functional cycles after {register} at instruction 41, got {timeoutDelay} ns from entry");
                        portA.OnGPIO(sclPin, true);
                        Equal(bus.ReadDoubleWord(Status) & (BusBusy | timeoutFlag), 0, "Releasing SCL clears BUSY and TOIF");
                        Expect(!controller.MasterIRQ.IsSet, "Releasing SCL lowers the timeout IRQ");
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        controller.MasterIRQ.RemoveStateChangedHook(RecordTimeout);
                        cpu.RemoveHook(entry, RecordEntry);
                        bus.WriteDoubleWord(ClockControl, fircClock | 2);
                        bus.WriteDoubleWord(sclMux, previousMux);
                        portA.ReleaseExternalInput(sclPin);
                        bus.WriteDoubleWord(systemClock, previousClock);
                    }

                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }

                    void RecordTimeout(bool asserted)
                    {
                        if(asserted)
                        {
                            timeoutTime ??= machine.ClockSource.CurrentValue.Ticks;
                        }
                    }
                }
            }

            public void CheckGuestOperationErrorRecovery(IMachine machine)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                CheckGuestOperationErrorRecovery(machine, cpu, useBoundary: true);
                CheckGuestOperationErrorRecovery(machine, cpu, useBoundary: false);
            }

            private void CheckGuestOperationErrorRecovery(IMachine machine, YuntuCortexM cpu, bool useBoundary)
            {
                const uint vectors = 0x20000000, entry = 0x20000900, stack = 0x20001000;
                const uint timeoutFlag = 1u << 8, pointer = 0x20, cpuMips = 10, instructionsBeforeWrite = 41;
                var lastPrefixInstruction = useBoundary ? "b.n clear_operrif" : "nop";
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                target.Reset();
                Configure();
                bus.WriteDoubleWord(Timeout, 3); // 64 µs at the divided 12 MHz clock.
                bus.WriteDoubleWord(Interrupts, timeoutFlag | RxReady);
                Command(0x1a0);
                Command(pointer);
                RunFor(180);
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | OperationError | StopFlag), BusBusy | OperationError,
                    "The EEPROM pointer finishes with a TX underflow and leaves the transfer open");
                Command(0x1a1);
                Command(0x401);
                Command(0x200);
                RunFor(64);
                Equal(TxCount, 3, "The repeated START, receive and STOP wait for OPERRIF acknowledgement");
                Equal(RxCount, 0, "The stopped command queue has received no data");
                Equal(bus.ReadDoubleWord(Status) & (OperationError | timeoutFlag), OperationError | timeoutFlag,
                    "The underflow holds SCL low through the timeout");
                Expect(controller.MasterIRQ.IsSet, "TOIE reports the stalled command queue before guest recovery");

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{Status & 0xffff}
movt r0, #{Status >> 16}
movw r1, #{OperationError}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
clear_operrif:
str r1, [r0]
wfi
b .");

                ulong? entryTime = null, recovery = null, firstReceive = null;
                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordIRQ(bool asserted)
                {
                    var now = machine.ClockSource.CurrentValue.Ticks;
                    if(asserted)
                    {
                        firstReceive ??= now;
                    }
                    else
                    {
                        recovery ??= now;
                    }
                }

                cpu.AddHook(entry, RecordEntry);
                controller.MasterIRQ.AddStateChangedHook(RecordIRQ);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(300);
                }
                finally
                {
                    cpu.IsHalted = true;
                    controller.MasterIRQ.RemoveStateChangedHook(RecordIRQ);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                Expect(entryTime.HasValue && recovery.HasValue, "The guest reaches OPERRIF W1C and releases the timeout IRQ");
                var releaseDelay = recovery - entryTime;
                var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                Expect(releaseDelay == expectedDelay,
                    $"OPERRIF W1C releases I2C at its instruction boundary, expected {expectedDelay} ns after entry, got {releaseDelay} ns");
                Expect(firstReceive - recovery == 180_000, "The repeated START and first received byte take 180 µs after OPERRIF W1C");
                Equal(TxCount, 0, "The recovered sequence drains the command FIFO");
                Equal(RxCount, 2, "The recovered sequence receives both bytes");
                Equal(bus.ReadDoubleWord(Data), pointer, "The restarted read preserves the EEPROM pointer");
                Equal(bus.ReadDoubleWord(Data), pointer + 1, "The restarted read preserves receive order");
                Equal(bus.ReadDoubleWord(Status) & (BusBusy | OperationError | timeoutFlag | StopFlag), StopFlag,
                    "The recovered transfer ends with STOP and no pending error");
                Equal(target.Transmissions, 1, "The recovered combined transfer ends once");
            }

            public void CheckGuestMasterInterruptEnable(IMachine machine)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000900, stack = 0x20001000;
                    const uint cpuMips = 10, instructionsBeforeWrite = 41;
                    var lastPrefixInstruction = useBoundary ? "b.n enable_stopie" : "nop";
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    target.Reset();
                    Configure();
                    Command(0x1a0);
                    Command(0x02);
                    Command(0x200);
                    RunFor(200);
                    Equal(target.Transmissions, 1, "The test target receives a STOP before the guest enables STOPIE");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | OperationError | StopFlag), StopFlag,
                        "A finished transfer leaves STOPIF pending without an active transfer");
                    Expect(!controller.MasterIRQ.IsSet, "The pending STOPIF is masked before the guest write");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{Interrupts & 0xffff}
movt r0, #{Interrupts >> 16}
movs r1, #{StopFlag}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
enable_stopie:
str r1, [r0]
wfi
b .");

                    ulong? entryTime = null, interruptTime = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool asserted)
                    {
                        if(asserted) interruptTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }

                    cpu.AddHook(entry, RecordEntry);
                    controller.MasterIRQ.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        controller.MasterIRQ.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    Expect(entryTime.HasValue && interruptTime.HasValue, "The guest MIE write exposes the pending STOP IRQ");
                    var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                    var interruptDelay = interruptTime - entryTime;
                    Expect(interruptDelay == expectedDelay,
                        $"The MIE store raises the STOP IRQ at its instruction boundary, expected {expectedDelay} ns after entry, got {interruptDelay} ns");
                    Equal(bus.ReadDoubleWord(Interrupts), StopFlag, "The guest enables only STOPIE");
                    Expect(controller.MasterIRQ.IsSet, "Enabling STOPIE raises the still-pending STOP interrupt");
                    bus.WriteDoubleWord(Interrupts, 0);
                    Expect(!controller.MasterIRQ.IsSet, "Masking STOPIE lowers the IRQ");
                    Equal(bus.ReadDoubleWord(Status) & StopFlag, StopFlag, "Masking the interrupt preserves STOPIF");
                    bus.WriteDoubleWord(Interrupts, StopFlag);
                    Expect(controller.MasterIRQ.IsSet, "Unmasking STOPIE exposes the same STOPIF");
                    bus.WriteDoubleWord(Status, StopFlag);
                    Expect(!controller.MasterIRQ.IsSet, "Acknowledging STOPIF lowers the IRQ");
                }
            }

            public void CheckGuestMasterStatusAcknowledge(IMachine machine)
            {
                const uint vectors = 0x20000000, entry = 0x20000900, stack = 0x20001000;
                const uint matchRegister = Base + 0x20, matchFlag = 1u << 9, matchAny = 3u << 16, pointer = 0x24;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                target.Reset();
                Configure(1 | matchAny);
                bus.WriteDoubleWord(matchRegister, pointer);
                bus.WriteDoubleWord(Interrupts, StopFlag);
                Command(0x1a0);
                Command(pointer);
                Command(0x1a1);
                Command(0x400);
                RunFor(180);
                Command(0x200);
                RunFor(200);
                Expect(controller.MasterIRQ.IsSet, "STOPIF raises IRQ24 with MATIF masked");

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                // Neither W1C writes a blocking flag. The received byte stays queued through both acknowledgements.
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{Status & 0xffff}
movt r0, #{Status >> 16}
movs r1, #{StopFlag}
movw r2, #{matchFlag}
ldr.n r3, [r0]
.rept 4
nop
.endr
str.n r1, [r0]
ldr.n r4, [r0]
.rept 3
nop
.endr
str.n r2, [r0, #{Interrupts - Status}]
.rept 4
nop
.endr
str.n r2, [r0]
ldr.n r5, [r0]
ldrb.n r6, [r0, #{Data - Status}]
wfi
b .");
                var edges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                controller.MasterIRQ.AddStateChangedHook(RecordIRQ);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(5);
                }
                finally
                {
                    cpu.IsHalted = true;
                    controller.MasterIRQ.RemoveStateChangedHook(RecordIRQ);
                }

                Expect(edges.Count == 3 && edges[0] == (1_000UL, false) && edges[1] == (1_500UL, true)
                    && edges[2] == (2_000UL, false),
                    $"Expected IRQ24 low/high/low at 1000/1500/2000 ns, got {string.Join(", ", edges)}");
                Equal((uint)cpu.GetRegister(3).RawValue, TxReady | RxReady | StopFlag | matchFlag, "MSTAT reports STOP and match");
                Equal((uint)cpu.GetRegister(4).RawValue, TxReady | RxReady | matchFlag, "STOPIF W1C preserves MATIF");
                Equal((uint)cpu.GetRegister(5).RawValue, TxReady | RxReady, "MATIF W1C preserves RXIF");
                Equal((uint)cpu.GetRegister(6).RawValue, pointer, "the guest receives the matching EEPROM byte");
                Equal(bus.ReadDoubleWord(Status), TxReady, "reading MDATA drains the only queued byte");
                Equal(target.ReadRequests, 1, "the matching read executes once");
                Equal(target.Transmissions, 1, "the combined read ends with one STOP");
            }

            public void CheckGuestTargetRepeatStartAcknowledge(IMachine machine, YuntuGPIO portA)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000b00, stack = 0x20001000;
                    const uint slaveControl = Base + 0x100, slaveStatus = Base + 0x10c, slaveInterrupts = Base + 0x110;
                    const uint slaveAddress = Base + 0x11c, receivedAddress = Base + 0x120;
                    const uint addressValid = 1u << 3, repeatedStart = 1u << 5;
                    const uint addressStall = 1u << 4, receiveStall = 1u << 6, transmitStall = 1u << 7;
                    const uint address = 0x54, cpuMips = 10, instructionsBeforeWrite = 41;
                    const uint sdaMux = 0x40012008, sclMux = 0x4001200c, i2cFunction = 3u << 8;
                    const uint gpioClock = 0x4007d044, gpioInput = 0x40011010;
                    const int sda = 2, scl = 3;
                    const uint statusMask = repeatedStart | BusBusy | StopFlag | addressValid;
                    var savedGpioClock = bus.ReadDoubleWord(gpioClock);
                    var lastPrefixInstruction = useBoundary ? "b.n clear_rsif" : "nop";

                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(gpioClock, (savedGpioClock | 1) & ~2u);
                    bus.WriteDoubleWord(ClockControl, 3);
                    bus.WriteDoubleWord(ClockControl, 1);
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    bus.WriteDoubleWord(sdaMux, i2cFunction);
                    bus.WriteDoubleWord(sclMux, i2cFunction);
                    bus.WriteDoubleWord(slaveAddress, address);
                    bus.WriteDoubleWord(slaveInterrupts, repeatedStart | addressValid);
                    bus.WriteDoubleWord(slaveControl, 1 | addressStall | receiveStall | transmitStall);
                    portA.OnGPIO(sda, false); // START.
                    ClockAddress();
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address, "The first write address is consumed before ACK");
                    ClockAck();
                    portA.OnGPIO(scl, true);
                    portA.OnGPIO(sda, false); // Repeated START.
                    Equal(bus.ReadDoubleWord(slaveStatus) & statusMask, BusBusy | repeatedStart,
                        "The external repeated START latches RSIF before the next address");
                    Expect(controller.SlaveIRQ.IsSet, "RSIE raises the target IRQ while the next address is still on hold");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{slaveStatus & 0xffff}
movt r0, #{slaveStatus >> 16}
movs r1, #{repeatedStart}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
clear_rsif:
str r1, [r0]
wfi
b .");

                    ulong? entryTime = null, irqCleared = null;
                    cpu.AddHook(entry, RecordEntry);
                    controller.SlaveIRQ.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                        cpu.IsHalted = true;
                        var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                        var irqDelay = irqCleared - entryTime;
                        Expect(irqDelay == expectedDelay,
                            $"SSTS.RSIF W1C lowers the target IRQ at its instruction boundary, expected {expectedDelay} ns after entry, got {irqDelay} ns");
                        Equal(bus.ReadDoubleWord(slaveStatus) & statusMask, BusBusy, "RSIF W1C leaves the new transfer active");
                        Expect(!controller.SlaveIRQ.IsSet, "The repeated START acknowledgement lowers SlaveIRQ");

                        ClockAddress();
                        Equal(bus.ReadDoubleWord(slaveStatus) & statusMask, BusBusy | addressValid,
                            "The next address is captured independently of the cleared RSIF");
                        Expect(controller.SlaveIRQ.IsSet, "ADDRIE raises a fresh IRQ for the next address");
                        Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address, "SRADDR reports the second write address");
                        Expect(!controller.SlaveIRQ.IsSet, "Reading SRADDR acknowledges the new address IRQ");
                        ClockAck();
                        portA.OnGPIO(sda, false);
                        portA.OnGPIO(scl, true);
                        portA.OnGPIO(sda, true); // STOP.
                        Equal(bus.ReadDoubleWord(slaveStatus) & statusMask, StopFlag, "The new addressed transfer still sees a valid STOP");
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        controller.SlaveIRQ.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                        bus.WriteDoubleWord(ClockControl, 3);
                        bus.WriteDoubleWord(sdaMux, 0);
                        bus.WriteDoubleWord(sclMux, 0);
                        portA.ReleaseExternalInput(sda);
                        portA.ReleaseExternalInput(scl);
                        bus.WriteDoubleWord(gpioClock, savedGpioClock);
                    }

                    void ClockAddress()
                    {
                        for(var bit = 7; bit >= 0; bit--)
                        {
                            portA.OnGPIO(scl, false);
                            portA.OnGPIO(sda, (address & (1u << bit)) != 0);
                            portA.OnGPIO(scl, true);
                        }
                    }

                    void ClockAck()
                    {
                        portA.OnGPIO(scl, false);
                        portA.OnGPIO(sda, true);
                        portA.OnGPIO(scl, true);
                        Equal((bus.ReadDoubleWord(gpioInput) >> sda) & 1, 0, "The target drives the address ACK on SDA");
                        portA.OnGPIO(scl, false);
                    }

                    void RecordEntry(ICpuSupportingGdb _, ulong pc)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }

                    void RecordInterrupt(bool asserted)
                    {
                        if(!asserted)
                        {
                            irqCleared ??= machine.ClockSource.CurrentValue.Ticks;
                        }
                    }
                }
            }

            public void CheckGuestTargetAddressStallTimeout(IMachine machine)
            {
                const uint vectors = 0x20000000, entry = 0x20000100, marker = 0x20000600;
                const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveData = peerBase + 0x114;
                const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                const uint addressValid = 1u << 3, addressStall = 1u << 4, timeoutFlag = 1u << 8;
                const uint address = 0x54, payload = 0x37;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                bus.WriteDoubleWord(peerClock, I2CClock | 2);
                Configure();
                bus.WriteDoubleWord(Timeout, 3); // 3 * 256 cycles at 12 MHz = 64 us.
                bus.WriteDoubleWord(Interrupts, timeoutFlag);
                bus.WriteDoubleWord(peerClock, I2CClock);
                bus.WriteDoubleWord(slaveAddress, address);
                bus.WriteDoubleWord(slaveControl, 1);
                Command(0x100 | address);
                Command(payload);
                Command(0x200);
                RunFor(90);
                Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | addressValid), BusBusy | addressValid,
                    "I2C1 holds an unread address while the next byte is scheduled");
                Expect(!controller.MasterIRQ.IsSet, "I2C0 has no line-low timeout before ADRSTALL");

                bus.WriteDoubleWord(vectors, 0x20001000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(marker, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 1;
                // The SCTRL store at 8 us arms TOIF at 72 us, between SRAM stores at 70 and 74 us.
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{slaveControl & 0xffff}
movt r0, #{slaveControl >> 16}
movw r1, #{marker & 0xffff}
movt r1, #{marker >> 16}
movs r2, #{1 | addressStall}
movs r3, #1
movs r4, #2
str r2, [r0]
.rept 61
nop
.endr
str r3, [r1]
.rept 3
nop
.endr
str r4, [r1]
wfi
b .");
                var start = machine.ClockSource.CurrentValue.Ticks;
                ulong? timeoutAt = null;
                uint markerAtTimeout = 0;
                void RecordTimeout(bool asserted)
                {
                    if(asserted)
                    {
                        timeoutAt = machine.ClockSource.CurrentValue.Ticks - start;
                        markerAtTimeout = bus.ReadDoubleWord(marker);
                    }
                }
                controller.MasterIRQ.AddStateChangedHook(RecordTimeout);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(80);
                    cpu.IsHalted = true;
                    Expect(timeoutAt == 72_000 && markerAtTimeout == 1,
                        $"Expected TOIE at 72000 ns between the SRAM stores, got {timeoutAt} ns with marker {markerAtTimeout}");
                    Equal(bus.ReadDoubleWord(marker), 2, "the guest completes the store after the timeout");
                    Equal(bus.ReadDoubleWord(Status) & (timeoutFlag | StopFlag), timeoutFlag, "ADRSTALL raises TOIF before STOP");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address, "SRADDR releases ADRSTALL");
                    Expect((bus.ReadDoubleWord(Status) & timeoutFlag) == 0 && !controller.MasterIRQ.IsSet,
                        "releasing the address clears TOIF and the master IRQ");
                    RunFor(120);
                    Equal(bus.ReadDoubleWord(slaveData), payload, "I2C1 receives the pending byte");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "I2C0 retires the queued STOP");
                }
                finally
                {
                    cpu.IsHalted = true;
                    controller.MasterIRQ.RemoveStateChangedHook(RecordTimeout);
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                }
            }

            public void CheckGuestTargetAddressResume(IMachine machine, YuntuGPIO portA)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true, addressInData: false);
                RunTrial(useBoundary: true, addressInData: true);
                RunTrial(useBoundary: false, addressInData: false);
                RunTrial(useBoundary: false, addressInData: true);

                void RunTrial(bool useBoundary, bool addressInData)
                {
                    const uint vectors = 0x20000000, entry = 0x20000b00, result = 0x20000c00, stack = 0x20001000;
                    const uint slaveControl = Base + 0x100, slaveStatus = Base + 0x10c, slaveInterrupts = Base + 0x110;
                    const uint slaveData = Base + 0x114, slaveAddress = Base + 0x11c, receivedAddress = Base + 0x120;
                    const uint addressStall = 1u << 4, addressValid = 1u << 3, targetOperationError = 1u << 13;
                    const uint receiveAddressInData = 1u << 20;
                    const uint address = 0x54, payload = 0xd3, cpuMips = 10, instructionsBeforeRead = 41;
                    const int sda = 2, scl = 3;
                    const uint sdaMux = 0x40012008, sclMux = 0x4001200c, i2cFunction = 3u << 8;
                    const uint gpioClock = 0x4007d044, gpioInput = 0x40011010;
                    const uint sdaHigh = 1u << sda, sclHigh = 1u << scl;
                    var lastPrefixInstruction = useBoundary ? "b.n read_address" : "nop";
                    var firstRegister = addressInData ? slaveData : receivedAddress;
                    var readRegister = addressInData ? "SDATA" : "SRADDR";
                    var readInstruction = addressInData ? "ldmia.w r0!, {r1-r4}" : "ldr r1, [r0]";
                    var saveRemainingResults = addressInData ? @"
str r2, [r5, #4]
str r3, [r5, #8]
str r4, [r5, #12]
str r0, [r5, #16]" : string.Empty;
                    var savedGpioClock = bus.ReadDoubleWord(gpioClock);
                    uint ReadPads() => bus.ReadDoubleWord(gpioInput) & (sdaHigh | sclHigh);

                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(gpioClock, (savedGpioClock | 1) & ~2u);
                    bus.WriteDoubleWord(ClockControl, 3);
                    bus.WriteDoubleWord(ClockControl, 1);
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    bus.WriteDoubleWord(sdaMux, i2cFunction);
                    bus.WriteDoubleWord(sclMux, i2cFunction);
                    bus.WriteDoubleWord(slaveAddress, address);
                    bus.WriteDoubleWord(slaveInterrupts, addressValid);
                    bus.WriteDoubleWord(slaveControl, 1 | addressStall | (addressInData ? receiveAddressInData : 0));
                    portA.OnGPIO(sda, false); // START.
                    WriteByte(address);
                    BeginAck();
                    Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, addressValid, "The pending address keeps ADDRIF set");
                    Expect(controller.SlaveIRQ.IsSet, "ADDRIE reports the unread address");
                    Equal(ReadPads() & sclHigh, 0, $"ADRSTALL holds the ninth SCL edge until the CPU reads {readRegister}");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    for(var offset = 0u; offset <= 16; offset += 4)
                    {
                        bus.WriteDoubleWord(result + offset, uint.MaxValue);
                    }
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{firstRegister & 0xffff}
movt r0, #{firstRegister >> 16}
.rept {instructionsBeforeRead - 3}
nop
.endr
{lastPrefixInstruction}
read_address:
{readInstruction}
ldr r5, ={result}
str r1, [r5]
{saveRemainingResults}
wfi
b .");

                    ulong? entryTime = null, releaseTime = null;
                    uint? releasePads = null;
                    var readOffsets = new long[4];
                    var readCount = 0;
                    var readsBeforeRelease = -1;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordRelease()
                    {
                        var levels = ReadPads();
                        if((levels & sclHigh) != 0 && !releaseTime.HasValue)
                        {
                            releaseTime = machine.ClockSource.CurrentValue.Ticks;
                            releasePads = levels;
                            readsBeforeRelease = readCount;
                        }
                    }
                    uint RecordRead(uint value, long offset)
                    {
                        if(readCount < readOffsets.Length)
                        {
                            readOffsets[readCount] = offset;
                        }
                        readCount++;
                        return value;
                    }

                    cpu.AddHook(entry, RecordEntry);
                    controller.TargetPadDriveChanged += RecordRelease;
                    if(addressInData)
                    {
                        bus.SetHookAfterPeripheralRead<uint>(controller, RecordRead);
                    }
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                        cpu.IsHalted = true;
                        Expect(entryTime.HasValue, "The CPU reaches the target address handler");
                        Equal(bus.ReadDoubleWord(result), addressInData ? address : 0x8000 | address,
                            $"The CPU reads the pending write address from {readRegister}");
                        Expect(releasePads == sclHigh, "Unlocking the ninth clock leaves the address ACK on SDA");
                        var releaseDelay = releaseTime - entryTime;
                        var expectedDelay = 1000 * instructionsBeforeRead / cpuMips;
                        Expect(releaseDelay == expectedDelay,
                            $"The {readRegister} read releases ADRSTALL at its instruction boundary, expected {expectedDelay} ns after entry, got {releaseDelay} ns");
                        if(addressInData)
                        {
                            Equal(bus.ReadDoubleWord(result + 4), 0, "LDMIA loads the current SACK value");
                            Equal(bus.ReadDoubleWord(result + 8), address, "LDMIA loads the configured SADDR value");
                            Equal(bus.ReadDoubleWord(result + 12), address, "SRADDR has no VALID bit after the preceding SDATA read");
                            Equal(bus.ReadDoubleWord(result + 16), slaveData + 16, "LDMIA writes back past all four registers");
                            Equal((uint)readCount, 4, "LDMIA reads each register exactly once");
                            for(var index = 0; index < readOffsets.Length; index++)
                            {
                                Equal((uint)readOffsets[index], slaveData - Base + (uint)(4 * index), "LDMIA reads the registers in address order");
                            }
                            Equal((uint)readsBeforeRelease, 0, "SCL rises during the first SDATA read before subsequent accesses");
                        }
                        Equal(bus.ReadDoubleWord(slaveStatus) & addressValid, 0, $"Reading {readRegister} clears ADDRIF");
                        Expect(!controller.SlaveIRQ.IsSet, "Consuming the address lowers its IRQ");

                        WriteByte(payload);
                        BeginAck();
                        Equal(ReadPads(), sclHigh, "The target acknowledges the data after releasing ADRSTALL");
                        Equal(bus.ReadDoubleWord(slaveData), payload, "The data byte reaches SDATA after the address stall");
                        portA.OnGPIO(scl, false);
                        portA.OnGPIO(sda, false);
                        portA.OnGPIO(scl, true);
                        portA.OnGPIO(sda, true); // STOP.
                        Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | targetOperationError | StopFlag), StopFlag,
                            "The resumed target transaction ends with STOP and no operation error");
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        if(addressInData)
                        {
                            bus.SetHookAfterPeripheralRead<uint>(controller, null);
                        }
                        controller.TargetPadDriveChanged -= RecordRelease;
                        cpu.RemoveHook(entry, RecordEntry);
                        bus.WriteDoubleWord(ClockControl, 3);
                        bus.WriteDoubleWord(sdaMux, 0);
                        bus.WriteDoubleWord(sclMux, 0);
                        portA.ReleaseExternalInput(sda);
                        portA.ReleaseExternalInput(scl);
                        bus.WriteDoubleWord(gpioClock, savedGpioClock);
                    }

                    void WriteByte(uint value)
                    {
                        for(var bit = 7; bit >= 0; bit--)
                        {
                            portA.OnGPIO(scl, false);
                            portA.OnGPIO(sda, (value & (1u << bit)) != 0);
                            portA.OnGPIO(scl, true);
                        }
                    }
                    void BeginAck()
                    {
                        portA.OnGPIO(scl, false);
                        portA.OnGPIO(sda, true);
                        portA.OnGPIO(scl, true);
                    }
                }
            }

            public void CheckGuestTargetTransmitResume(IMachine machine, YuntuGPIO portA)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000b00, results = 0x20000c00, stack = 0x20001000;
                    const uint slaveControl = Base + 0x100, slaveStatus = Base + 0x10c, slaveData = Base + 0x114;
                    const uint slaveAddress = Base + 0x11c, receivedAddress = Base + 0x120;
                    const uint transmitStall = 1u << 7, masterActive = 1u << 17, targetOperationError = 1u << 13;
                    const uint readAddress = 0x55, payload = 0x96, cpuMips = 10, instructionsBeforeWrite = 41;
                    const int sda = 2, scl = 3;
                    const uint sdaMux = 0x40012008, sclMux = 0x4001200c, i2cFunction = 3u << 8;
                    const uint gpioClock = 0x4007d044, gpioInput = 0x40011010;
                    const uint sdaHigh = 1u << sda, sclHigh = 1u << scl, bothHigh = sdaHigh | sclHigh;
                    var lastPrefixInstruction = useBoundary ? "b.n write_sdata" : "nop";
                    var savedGpioClock = bus.ReadDoubleWord(gpioClock);
                    uint ReadPads() => bus.ReadDoubleWord(gpioInput) & bothHigh;

                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(gpioClock, (savedGpioClock | 1) & ~2u);
                    bus.WriteDoubleWord(ClockControl, 3);
                    bus.WriteDoubleWord(ClockControl, 1); // The unfiltered target is clocked through SCL.
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    bus.WriteDoubleWord(sdaMux, i2cFunction);
                    bus.WriteDoubleWord(sclMux, i2cFunction);
                    bus.WriteDoubleWord(slaveAddress, readAddress & ~1u);
                    bus.WriteDoubleWord(slaveControl, 1 | transmitStall);
                    portA.OnGPIO(sda, false); // START.
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        portA.OnGPIO(scl, false);
                        portA.OnGPIO(sda, (readAddress & (1u << bit)) != 0);
                        portA.OnGPIO(scl, true);
                    }
                    portA.OnGPIO(scl, false);
                    portA.OnGPIO(sda, true);
                    portA.OnGPIO(scl, true);
                    Equal(ReadPads(), sclHigh, "The target acknowledges the read address before stretching");
                    portA.OnGPIO(scl, false);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | readAddress, "SRADDR records the external read address");
                    portA.OnGPIO(scl, true);
                    Equal(ReadPads(), sdaHigh, "The external controller releases SCL, which TXSTALL holds low");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    bus.WriteDoubleWord(results, 0);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{slaveData & 0xffff}
movt r0, #{slaveData >> 16}
movs r1, #{payload}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
write_sdata:
strb r1, [r0]
ldr r2, ={results}
str r1, [r2]
wfi
b .");

                    ulong? entryTime = null, releaseTime = null;
                    uint? releasePads = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordRelease()
                    {
                        var levels = ReadPads();
                        if((levels & sclHigh) != 0 && !releaseTime.HasValue)
                        {
                            releaseTime = machine.ClockSource.CurrentValue.Ticks;
                            releasePads = levels;
                        }
                    }

                    cpu.AddHook(entry, RecordEntry);
                    controller.TargetPadDriveChanged += RecordRelease;
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                        cpu.IsHalted = true;
                        Expect(entryTime.HasValue, "The CPU reaches the target transmit routine");
                        Equal(bus.ReadDoubleWord(results), payload, "The CPU returns from the SDATA byte store");
                        Expect(releasePads == bothHigh, "The SDATA store releases SCL with the first SDA data bit ready");
                        var releaseDelay = releaseTime - entryTime;
                        var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                        Expect(releaseDelay == expectedDelay,
                            $"The SDATA store releases TXSTALL at its instruction boundary, expected {expectedDelay} ns after entry, got {releaseDelay} ns");

                        uint received = 0;
                        for(var bit = 0; bit < 8; bit++)
                        {
                            var levels = ReadPads();
                            Expect((levels & sclHigh) != 0, "SCL is high when the external controller reads SDA");
                            received = (received << 1) | ((levels & sdaHigh) != 0 ? 1u : 0);
                            portA.OnGPIO(scl, false);
                            if(bit != 7)
                            {
                                portA.OnGPIO(scl, true);
                            }
                        }
                        Equal(received, payload, "The external controller reads all eight bits of the guest SDATA byte");
                        portA.OnGPIO(scl, true); // NACK.
                        Equal(ReadPads(), bothHigh, "The target releases SDA for the controller NACK");
                        portA.OnGPIO(scl, false);
                        portA.OnGPIO(sda, false);
                        portA.OnGPIO(scl, true);
                        portA.OnGPIO(sda, true); // STOP.
                        Equal(bus.ReadDoubleWord(slaveStatus) & (BusBusy | masterActive | targetOperationError | StopFlag), StopFlag,
                            "The stretched target read ends with STOP and no operation error");
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        controller.TargetPadDriveChanged -= RecordRelease;
                        cpu.RemoveHook(entry, RecordEntry);
                        bus.WriteDoubleWord(ClockControl, 3);
                        bus.WriteDoubleWord(sdaMux, 0);
                        bus.WriteDoubleWord(sclMux, 0);
                        portA.ReleaseExternalInput(sda);
                        portA.ReleaseExternalInput(scl);
                        bus.WriteDoubleWord(gpioClock, savedGpioClock);
                    }
                }
            }

            public void CheckGuestTargetReceiveStop(IMachine machine)
                => CheckGuestTargetReceiveStop(machine, releaseWithControl: false);

            public void CheckGuestTargetControlReceiveStop(IMachine machine)
                => CheckGuestTargetReceiveStop(machine, releaseWithControl: true);

            private void CheckGuestTargetReceiveStop(IMachine machine, bool releaseWithControl)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000d00, results = 0x20000e00, stack = 0x20001000;
                    const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                    const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                    const uint slaveInterrupts = peerBase + 0x110, slaveData = peerBase + 0x114;
                    const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                    const uint receiveStall = 1u << 6, active = 1u << 17;
                    const uint address = 0x54, payload = 0x37, cpuMips = 10, instructionsBeforeAccess = 41;
                    const ulong stopDuration = 10_000;
                    var accessAddress = releaseWithControl ? slaveControl : slaveData;
                    var prepareValue = releaseWithControl ? "movs r1, #1" : "";
                    var prefixNops = instructionsBeforeAccess - (releaseWithControl ? 6u : 5u);
                    var lastPrefixInstruction = useBoundary ? "b.n release_target" : "nop";
                    var release = releaseWithControl ? "str r1, [r0]" : "ldrb r1, [r0]\nstr r1, [r2]";
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(peerClock, I2CClock);
                    bus.WriteDoubleWord(slaveAddress, address);
                    bus.WriteDoubleWord(slaveInterrupts, releaseWithControl ? StopFlag : RxReady | StopFlag);
                    bus.WriteDoubleWord(slaveControl, 1 | receiveStall);
                    Command(0x100 | address);
                    Command(payload);
                    Command(0x200);
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | address, "The virtual target accepts the write address");
                    RunFor(90);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | StopFlag), RxReady, "The received byte raises RXIF before STOP");
                    Expect(peer.SlaveIRQ.IsSet == !releaseWithControl, "The pending RX byte asserts the IRQ only with RXIE enabled");

                    bus.WriteDoubleWord(ClockControl, I2CClock & ~1u);
                    RunFor(30);
                    Equal(TxCount, 1, "The gated master leaves the STOP in its command FIFO");
                    bus.WriteDoubleWord(ClockControl, I2CClock);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | StopFlag), RxReady, "Reopening the master gate preserves the target byte");
                    Equal(TxCount, 1, "The STOP still waits for the target to release RXSTALL");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    bus.WriteDoubleWord(results, uint.MaxValue);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{accessAddress & 0xffff}
movt r0, #{accessAddress >> 16}
movw r2, #{results & 0xffff}
movt r2, #{results >> 16}
{prepareValue}
.rept {prefixNops}
nop
.endr
{lastPrefixInstruction}
release_target:
{release}
wfi
b .");

                    ulong? entryTime = null, receiveIrqCleared = null, stopIrqRaised = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool asserted)
                    {
                        var now = machine.ClockSource.CurrentValue.Ticks;
                        if(asserted)
                        {
                            stopIrqRaised ??= now;
                        }
                        else
                        {
                            receiveIrqCleared ??= now;
                        }
                    }

                    cpu.AddHook(entry, RecordEntry);
                    peer.SlaveIRQ.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        peer.SlaveIRQ.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    var expectedDelay = 1000 * instructionsBeforeAccess / cpuMips;
                    var stopDelay = stopIrqRaised - entryTime;
                    if(releaseWithControl)
                    {
                        Expect(stopDelay == expectedDelay + stopDuration,
                            $"The guest SCTRL store releases STOP at its instruction boundary, expected {expectedDelay + stopDuration} ns from entry, got {stopDelay} ns");
                        Equal(bus.ReadDoubleWord(slaveControl), 1, "The SCTRL store clears RXSTALL with the target enabled");
                        Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | StopFlag | BusBusy | active), RxReady | StopFlag,
                            "The target ends with STOPIF and retains its pending RX byte");
                        Equal(bus.ReadByte(slaveData), payload, "Clearing RXSTALL preserves the target's received data");
                    }
                    else
                    {
                        Equal(bus.ReadDoubleWord(results), payload, "The guest SDATA byte load receives the pending data");
                        Expect(entryTime.HasValue && receiveIrqCleared.HasValue, "The guest reaches SDATA and clears the target RX IRQ");
                        var releaseDelay = receiveIrqCleared - entryTime;
                        Expect(releaseDelay == expectedDelay,
                            $"The SDATA load releases RXSTALL at its instruction boundary, expected {expectedDelay} ns after entry, got {releaseDelay} ns");
                        Expect(stopDelay == expectedDelay + stopDuration, "STOPIE asserts 10 µs after the guest releases RXSTALL");
                        Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | StopFlag | BusBusy | active), StopFlag,
                            "The target ends with STOPIF and an empty RX buffer");
                    }
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "The master completes the same STOP");
                    Equal(TxCount, 0, "The master retires the pending STOP command");
                }
            }

            public void CheckGuestTargetManualAcknowledgement(IMachine machine)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000400, stack = 0x20001000;
                    const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                    const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c;
                    const uint slaveInterrupts = peerBase + 0x110, slaveAck = peerBase + 0x118;
                    const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                    const uint ackIf = 1u << 2, addressIf = 1u << 3, ackStall = 1u << 5;
                    const uint addressByte = 0x54, cpuMips = 10, instructionsBeforeWrite = 41;
                    const ulong ackAndStopDuration = 20_000;
                    var lastPrefixInstruction = useBoundary ? "b.n write_sack" : "nop";
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(peerClock, I2CClock);
                    bus.WriteDoubleWord(slaveAddress, addressByte);
                    bus.WriteDoubleWord(slaveInterrupts, ackIf | StopFlag);
                    bus.WriteDoubleWord(slaveControl, 1 | ackStall);
                    Command(0x100 | addressByte);
                    Command(0x200);
                    RunFor(80);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | addressIf | StopFlag), ackIf | addressIf,
                        "The target requests an ACK after the first eight address clocks");
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | addressByte, "Firmware reads the matched address");
                    RunFor(30);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | addressIf | StopFlag), ackIf,
                        "Reading SRADDR leaves ACKSTALL pending until SACK is written");
                    Expect(peer.SlaveIRQ.IsSet, "ACKIE reports the stalled ninth clock");
                    Equal(TxCount, 1, "The master keeps STOP queued behind the ninth clock");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{slaveAck & 0xffff}
movt r0, #{slaveAck >> 16}
movs r1, #0
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
write_sack:
str r1, [r0]
wfi
b .");

                    ulong? entryTime = null, ackIrqCleared = null, stopIrqRaised = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool asserted)
                    {
                        var now = machine.ClockSource.CurrentValue.Ticks;
                        if(asserted)
                        {
                            stopIrqRaised ??= now;
                        }
                        else
                        {
                            ackIrqCleared ??= now;
                        }
                    }

                    cpu.AddHook(entry, RecordEntry);
                    peer.SlaveIRQ.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(30);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        peer.SlaveIRQ.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    Expect(entryTime.HasValue && ackIrqCleared.HasValue, "The SACK write clears the pending ACK IRQ");
                    var releaseDelay = ackIrqCleared - entryTime;
                    var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                    Expect(releaseDelay == expectedDelay,
                        $"The SACK store releases ACKSTALL at its instruction boundary, expected {expectedDelay} ns after entry, got {releaseDelay} ns");
                    Expect(stopIrqRaised - entryTime == expectedDelay + ackAndStopDuration,
                        "The ninth clock and STOP take 20 µs after the SACK write");
                    Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | StopFlag | BusBusy), StopFlag,
                        "The target ends with STOPIF and no outstanding ACK request");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), StopFlag,
                        "The master sees the software ACK and completes the queued STOP");
                    Equal(TxCount, 0, "The master retires the queued STOP");
                }
            }

            public void CheckGuestTargetStoreMultiple(IMachine machine)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000400, result = 0x20000c00, stack = 0x20001000;
                    const uint peerClock = ClockControl + 4, peerBase = 0x40024000;
                    const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveInterrupts = peerBase + 0x110;
                    const uint slaveAddress = peerBase + 0x11c, receivedAddress = peerBase + 0x120;
                    const uint ackIf = 1u << 2, ackStall = 1u << 5, transmitWhenIdle = 1u << 19;
                    const uint addressByte = 0x54, payload = 0x96, cpuMips = 10, instructionsBeforeStore = 41;
                    const ulong ackAndStopDuration = 20_000;
                    var lastPrefixInstruction = useBoundary ? "b.n write_target" : "nop";
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(ClockControl, I2CClock | 2);
                    bus.WriteDoubleWord(peerClock, I2CClock | 2);
                    Configure();
                    bus.WriteDoubleWord(peerClock, I2CClock);
                    bus.WriteDoubleWord(slaveAddress, addressByte);
                    bus.WriteDoubleWord(slaveInterrupts, ackIf | StopFlag);
                    bus.WriteDoubleWord(slaveControl, 1 | ackStall | transmitWhenIdle);
                    Equal(bus.ReadDoubleWord(slaveStatus) & TxReady, TxReady, "TXIF reports the empty target transmit buffer");
                    Command(0x100 | addressByte);
                    Command(0x200);
                    RunFor(80);
                    Equal(bus.ReadDoubleWord(receivedAddress), 0x8000 | addressByte, "The address read releases ADRSTALL");
                    RunFor(30);
                    Equal(bus.ReadDoubleWord(slaveStatus) & (ackIf | StopFlag), ackIf, "ACKSTALL holds the ninth clock for software");
                    Expect(peer.SlaveIRQ.IsSet, "ACKIE exposes the pending manual ACK");
                    Equal(TxCount, 1, "The pending STOP waits for the manual ACK");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    bus.WriteDoubleWord(result, 0);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{slaveInterrupts & 0xffff}
movt r0, #{slaveInterrupts >> 16}
movs r1, #{StopFlag}
movs r2, #{payload}
movs r3, #0
.rept {instructionsBeforeStore - 6}
nop
.endr
{lastPrefixInstruction}
write_target:
stmia.w r0!, {{r1-r3}}
ldr r4, ={result}
str r0, [r4]
wfi
b .");

                    ulong? entryTime = null, ackIrqCleared = null, stopIrqRaised = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool asserted)
                    {
                        var now = machine.ClockSource.CurrentValue.Ticks;
                        if(asserted) stopIrqRaised ??= now;
                        else ackIrqCleared ??= now;
                    }

                    cpu.AddHook(entry, RecordEntry);
                    peer.SlaveIRQ.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(30);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        peer.SlaveIRQ.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    Expect(entryTime.HasValue && ackIrqCleared.HasValue, "The first STMIA store removes the ACK interrupt enable");
                    var expectedDelay = 1000 * instructionsBeforeStore / cpuMips;
                    var disableDelay = ackIrqCleared - entryTime;
                    Expect(disableDelay == expectedDelay,
                        $"STMIA writes SIER at its instruction boundary, expected {expectedDelay} ns after entry, got {disableDelay} ns");
                    Expect(stopIrqRaised - ackIrqCleared == ackAndStopDuration, "The SACK beat resumes the ninth clock at the same instant as SIER");
                    Equal(bus.ReadDoubleWord(result), slaveInterrupts + 12, "The STMIA writes back after all three words");
                    Equal(bus.ReadDoubleWord(slaveInterrupts), StopFlag, "Only the STOP interrupt remains enabled");
                    Equal(bus.ReadDoubleWord(slaveStatus) & (TxReady | ackIf | StopFlag | BusBusy), StopFlag,
                        "SDATA fills the transmit buffer and SACK clears the request before STOP");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | Nack | StopFlag), StopFlag, "The master accepts the software ACK and issues STOP");
                    Equal(TxCount, 0, "The master retires the queued STOP");
                }
            }

            private void ConfigureByteDMA(uint channel, byte request, uint source, uint sourceStep, uint destination, uint destinationStep, uint count,
                uint options = DMADoneInterrupt)
            {
                const uint disableRequest = 1u << 3;
                var descriptor = DmaBase + 0x400 + 0x20 * channel;
                bus.WriteByte(DmaBase + 0x40 + channel, request);
                bus.WriteDoubleWord(descriptor, source);
                bus.WriteDoubleWord(descriptor + 4, sourceStep);
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, (count << 16) | destinationStep);
                bus.WriteDoubleWord(descriptor + 0x1c, (count << 16) | disableRequest | options);
            }

            public void CheckGuestReceivePopTxDMA(IMachine machine)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint systemClock = 0x4007c000, vectors = 0x20000000, entry = 0x20000100;
                    const uint fircConfig = systemClock + 0x10, activeEnable = 1;
                    const uint observations = 0x20000600, destination = observations + 12, source = observations + 16;
                    const uint descriptor = DmaBase + 0x400, requestEnable = DmaBase + 0x18;
                    const uint channel = 1, intervalFourCycles = 2u << 4, disableRequest = 1u << 3;
                    const uint txDmaEnable = 1u << 29, timeoutFlag = 1u << 8;
                    const byte payload = 0x37, canary = 0x5a;
                    var sram = (IBusPeripheral)machine["sysbus.sram"];
                    var destinationOffset = PeripheralOffset(destination);
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(fircConfig, activeEnable); // I2C uses FIRC independently of the DMA core clock.
                    bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
                    bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // DMA CORE_CLK at 1 MHz.
                    bus.WriteDoubleWord(DmaClockControl, 3);
                    bus.WriteDoubleWord(DmaClockControl, 1);
                    RunFor(3); // FIRC startup after a prior SIRC-only fixture.
                    target.Reset();
                    StageReceiveMatchWithFullFifo(0x400);
                    bus.WriteDoubleWord(TxFifo, 1);
                    bus.WriteDoubleWord(Control, bus.ReadDoubleWord(Control) | txDmaEnable);
                    Equal(TxCount, 1, "The staged match holds the next REC command at the TX watermark");

                    bus.WriteByte(source, payload);
                    bus.WriteByte(destination, canary);
                    bus.WriteDoubleWord(descriptor, source);
                    bus.WriteDoubleWord(descriptor + 4, 0);
                    bus.WriteDoubleWord(descriptor + 8, 1);
                    bus.WriteDoubleWord(descriptor + 0x10, destination);
                    bus.WriteDoubleWord(descriptor + 0x14, 1u << 16);
                    bus.WriteDoubleWord(descriptor + 0x1c, (1u << 16) | intervalFourCycles | disableRequest);
                    // Write to SRAM so the TX request can be observed without feeding another I2C command.
                    bus.WriteByte(DmaBase + 0x40, 45);
                    bus.WriteDoubleWord(requestEnable, channel);
                    Equal(bus.ReadDoubleWord(DmaBase + 0x1c) & channel, 0, "The nonempty TX FIFO at its watermark does not request DMA");

                    bus.WriteDoubleWord(vectors, 0x20001000);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    bus.WriteDoubleWord(observations, uint.MaxValue);
                    bus.WriteDoubleWord(observations + 4, uint.MaxValue);
                    bus.WriteDoubleWord(observations + 8, uint.MaxValue);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = 10;
                    var lastPrefixInstruction = useBoundary ? "b.n read_mdata" : "nop";
                    var afterLoad = useBoundary ? "b.n sample_sram" : "nop";
                    cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, ={Data}
ldr r1, ={observations}
.rept 37
nop
.endr
{lastPrefixInstruction}
read_mdata:
ldrb r2, [r0]
{afterLoad}
sample_sram:
str r2, [r1]
.rept 29
nop
.endr
ldrb r4, [r1, #12]
str r4, [r1, #4]
.rept 20
nop
.endr
ldrb r4, [r1, #12]
str r4, [r1, #8]
b .");

                    ulong? entryTime = null, readTime = null, writeTime = null;
                    var reads = 0u;
                    var writes = 0u;
                    cpu.AddHook(entry, RecordEntry);
                    bus.SetHookAfterPeripheralRead<byte>(controller, RecordRead);
                    bus.SetHookBeforePeripheralWrite<byte>(sram, RecordWrite);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        cpu.RemoveHook(entry, RecordEntry);
                        bus.SetHookAfterPeripheralRead<byte>(controller, null);
                        bus.SetHookBeforePeripheralWrite<byte>(sram, null);
                    }

                    Equal(reads, 1, "The guest load removes exactly one byte from MDATA");
                    Equal(bus.ReadDoubleWord(observations), 0x40, "The guest load returns the oldest receive byte");
                    var readDelay = readTime - entryTime;
                    Expect(readDelay is >= 4_100 and <= 4_200, $"The guest reads MDATA after 41 instructions, got {readDelay} ns from entry");
                    Equal(writes, 1, "The TX DMA request writes the scratch destination once");
                    Expect(writeTime - readTime == 4_000, "The TX DMA write follows the MDATA pop by four core cycles");
                    Equal(bus.ReadDoubleWord(observations + 4), canary, "The guest sees the canary before the TX DMA deadline");
                    Equal(bus.ReadDoubleWord(observations + 8), payload, "The guest sees the DMA store after the TX DMA deadline");
                    Equal(bus.ReadDoubleWord(DmaBase + 0x24) & channel, channel, "The TX descriptor completes");
                    Equal(TxCount, 0, "The pop lets the pending REC command leave the TX FIFO");
                    Equal(RxCount, 4, "The staged match takes the freed slot and keeps the RX FIFO full");
                    Equal(bus.ReadDoubleWord(Status) & timeoutFlag, timeoutFlag, "The full FIFO continues to hold SCL after TX DMA finishes");
                    Equal(target.ReadRequests, 1, "The queued REC has not clocked any additional data");

                    for(var expected = 0x41u; expected <= 0x43; expected++)
                    {
                        Equal(bus.ReadDoubleWord(Data), expected, "Older FIFO bytes retain their order");
                    }
                    Equal(bus.ReadDoubleWord(Data), 0x46, "The matched byte remains at the end of the FIFO");
                    Command(0x200);
                    RunFor(100);
                    Equal(bus.ReadDoubleWord(Data), 0x47, "The queued REC clocks its byte only after the FIFO has room");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "The master completes STOP after the resumed receive");

                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }

                    byte RecordRead(byte value, long offset)
                    {
                        if(offset == Data - Base)
                        {
                            reads++;
                            readTime = machine.ClockSource.CurrentValue.Ticks;
                        }
                        return value;
                    }

                    byte RecordWrite(byte value, long offset)
                    {
                        if(offset == destinationOffset)
                        {
                            writes++;
                            writeTime = machine.ClockSource.CurrentValue.Ticks;
                        }
                        return value;
                    }
                }
            }

            public void CheckGuestTargetRxDMAEnable(IMachine machine)
            {
                const uint peerBase = 0x40024000, peerClock = ClockControl + 4;
                const uint slaveControl = peerBase + 0x100, slaveStatus = peerBase + 0x10c, slaveAddresses = peerBase + 0x11c;
                const uint targetWithRxDMA = 1 | (1u << 28), i2cSircClock = 0x201;
                const byte payload = 0x37;
                PrepareGuestRxDMA(machine);
                bus.WriteDoubleWord(ClockControl, i2cSircClock | 2);
                bus.WriteDoubleWord(peerClock, i2cSircClock | 2);
                bus.WriteDoubleWord(ClockControl, i2cSircClock);
                bus.WriteDoubleWord(peerClock, i2cSircClock);
                bus.WriteDoubleWord(Timing, 0x0e0e0000);
                bus.WriteDoubleWord(Filter, 2);
                bus.WriteDoubleWord(Control, 1);
                bus.WriteDoubleWord(slaveAddresses, 0x54);
                bus.WriteDoubleWord(slaveControl, 1); // No RXSTALL: STOP completes before DMA is enabled.
                Command(0x154);
                Command(payload);
                Command(0x200);
                RunFor(200);
                Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | StopFlag | BusBusy), RxReady | StopFlag,
                    "I2C1 retains a received byte after STOP");

                CheckGuestRxDMAWrite(machine, peer, slaveControl, targetWithRxDMA, payload, useBoundary: false);
                Equal(bus.ReadDoubleWord(slaveStatus) & (RxReady | StopFlag), StopFlag, "DMA drains SDATA without clearing STOPIF");
            }

            public void CheckGuestRxWatermarkDMA(IMachine machine)
                => CheckGuestMasterRxDMATiming(machine, enableInControl: false, useBoundary: false);

            public void CheckGuestRxDMAEnable(IMachine machine)
            {
                CheckGuestMasterRxDMATiming(machine, enableInControl: true, useBoundary: true);
                CheckGuestMasterRxDMATiming(machine, enableInControl: true, useBoundary: false);
            }

            private void CheckGuestMasterRxDMATiming(IMachine machine, bool enableInControl, bool useBoundary)
            {
                const uint i2cSircClock = 0x201, i2cSircTiming = 0x0e0e0000, masterWithRxDMA = 1 | (1u << 28);
                const byte payload = 0x37;
                var initialRxCount = enableInControl ? 4u : 1u;
                PrepareGuestRxDMA(machine);
                bus.WriteDoubleWord(ClockControl, i2cSircClock | 2);
                target.Reset();
                bus.WriteDoubleWord(ClockControl, i2cSircClock);
                bus.WriteDoubleWord(Timing, i2cSircTiming);
                bus.WriteDoubleWord(Filter, 2);
                bus.WriteDoubleWord(Control, enableInControl ? 1u : masterWithRxDMA);
                bus.WriteDoubleWord(RxFifo, initialRxCount);
                Command(0x1a0);
                Command(payload); // The target's reset data equals its register address.
                Command(0x1a1);
                Command(enableInControl ? 0x404u : 0x400u);
                RunFor(270);
                Command(0x200);
                RunFor(enableInControl ? 500u : 100u);
                Equal(target.ReadRequests, 1, "The live I2C target supplies data before the guest enables the DMA request");
                Equal(RxCount, initialRxCount, "RXFIFO starts at its watermark");
                Equal(bus.ReadDoubleWord(Status) & RxReady, 0, "RXIF excludes equality at the watermark");
                if(enableInControl)
                {
                    Equal(TxCount, 1, "The full receive FIFO holds the fifth byte and the queued STOP");
                }

                CheckGuestRxDMAWrite(machine, controller, enableInControl ? Control : RxFifo,
                    enableInControl ? masterWithRxDMA : 0, payload, useBoundary);
                Equal(RxCount, initialRxCount - 1, "DMA removes exactly one byte from RXFIFO");
                if(enableInControl)
                {
                    RunFor(100);
                    Equal(RxCount, initialRxCount, "The fifth byte refills the FIFO after the DMA read releases the stall");
                    Equal(bus.ReadDoubleWord(Status) & (BusBusy | StopFlag), StopFlag, "The master completes the queued STOP");
                }
            }

            private void PrepareGuestRxDMA(IMachine machine)
            {
                const uint systemClock = 0x4007c000;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
                bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // DMA CORE_CLK at 1 MHz.
                bus.WriteDoubleWord(DmaClockControl, 3);
                bus.WriteDoubleWord(DmaClockControl, 1);
            }

            private void CheckGuestRxDMAWrite(IMachine machine, YuntuI2C receiver, uint register, uint setting, byte payload, bool useBoundary)
            {
                const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20000600, destination = observations + 8;
                const uint requestEnable = DmaBase + 0x18, channel = 1, intervalFourCycles = 2u << 4;
                const byte canary = 0x5a, masterRX = 44, targetRX = 8;
                const uint slaveData = 0x40024114;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var sram = (IBusPeripheral)machine["sysbus.sram"];
                var data = receiver == peer ? slaveData : Data;
                var sourceOffset = PeripheralOffset(data);
                var destinationOffset = PeripheralOffset(destination);
                var lastPrefixInstruction = useBoundary ? "b.n enable_dma" : "nop";
                bus.WriteByte(destination, canary);
                ConfigureByteDMA(0, receiver == peer ? targetRX : masterRX, data, 0, destination, 0, 1,
                    intervalFourCycles | (receiver == peer ? DMADoneInterrupt : 0));
                bus.WriteDoubleWord(requestEnable, channel);
                Equal(bus.ReadDoubleWord(DmaBase + 0x1c) & channel, 0, "the RX channel is armed without a peripheral request");

                bus.WriteDoubleWord(vectors, 0x20001000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observations, uint.MaxValue);
                bus.WriteDoubleWord(observations + 4, uint.MaxValue);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                // Read SRAM three and five microseconds after the store, without synchronizing through MMIO.
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{register & 0xffff}
movt r0, #{register >> 16}
movw r1, #{observations & 0xffff}
movt r1, #{observations >> 16}
movw r2, #{setting & 0xffff}
movt r2, #{setting >> 16}
.rept 32
nop
.endr
{lastPrefixInstruction}
enable_dma:
str.n r2, [r0]
.rept 29
nop
.endr
ldrb.n r3, [r1, #8]
str.n r3, [r1]
.rept 18
nop
.endr
ldrb.n r4, [r1, #8]
str.n r4, [r1, #4]
wfi
b .");
                var transfers = new List<(ulong Time, string Access, byte Value)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                byte RecordRead(byte value, long offset)
                {
                    if(offset == sourceOffset)
                    {
                        transfers.Add((machine.ClockSource.CurrentValue.Ticks - start, "RX", value));
                    }
                    return value;
                }
                byte RecordWrite(byte value, long offset)
                {
                    if(offset == destinationOffset)
                    {
                        transfers.Add((machine.ClockSource.CurrentValue.Ticks - start, "SRAM", value));
                    }
                    return value;
                }
                bus.SetHookAfterPeripheralRead<byte>(receiver, RecordRead);
                bus.SetHookBeforePeripheralWrite<byte>(sram, RecordWrite);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20);
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookAfterPeripheralRead<byte>(receiver, null);
                    bus.SetHookBeforePeripheralWrite<byte>(sram, null);
                }

                Expect(transfers.Count == 2 && transfers[0] == (4_000UL, "RX", payload) && transfers[1] == (8_000UL, "SRAM", payload),
                    $"Expected one DMA read from 0x{data:x} at 4000 ns and one SRAM write at 8000 ns, got {string.Join(", ", transfers)}");
                Equal(bus.ReadDoubleWord(observations), canary, "the guest sees the old byte before the DMA deadline");
                Equal(bus.ReadDoubleWord(observations + 4), payload, "the guest sees the DMA byte after four core cycles");
                Equal(bus.ReadDoubleWord(DmaBase + 0x24) & channel, channel, "the I2C RX descriptor completes");
                Equal(bus.ReadDoubleWord(requestEnable) & channel, 0, "DREQ disables the channel");
            }

            private long PeripheralOffset(ulong address)
            {
                var region = bus.WhatIsAt(address).RegistrationPoint;
                return (long)(address - region.Range.StartAddress + region.Offset);
            }

            private void Configure(uint masterControl = 1)
            {
                bus.WriteDoubleWord(ClockControl, I2CClock);
                bus.WriteDoubleWord(Timing, 0x3b3b0000);
                bus.WriteDoubleWord(Filter, 2);
                bus.WriteDoubleWord(Control, masterControl);
            }

            private void CheckResetValues()
            {
                Equal(bus.ReadDoubleWord(Control), 0, "master disabled on reset");
                Equal(bus.ReadDoubleWord(Timing), 0, "SCL timing reset");
                Equal(bus.ReadDoubleWord(Status), TxReady, "TXIF set on reset");
                Equal(bus.ReadDoubleWord(TxFifo), 0x02000000, "TXFIFO size and reset");
                Equal(bus.ReadDoubleWord(RxFifo), 0x02000000, "RXFIFO size and reset");
                Equal(bus.ReadDoubleWord(Data), 0x10000, "MDATA reset empty");
            }

            private void Command(uint command) => bus.WriteDoubleWord(Data, command);
            private uint TxCount => (bus.ReadDoubleWord(TxFifo) >> 8) & 7;
            private uint RxCount => (bus.ReadDoubleWord(RxFifo) >> 8) & 7;

            private static void RunFor(ulong microseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

            private static void RunForNanoseconds(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Expect(bool condition, string message)
            {
                if(!condition) throw new RecoverableException(message);
            }

            private static void Equal(uint actual, uint expected, string message)
                => Expect(actual == expected, $"{message}: expected 0x{expected:x}, got 0x{actual:x}");

            private const uint DMADoneInterrupt = 1u << 15;
            private const uint DmaBase = 0x40008000, DmaClockControl = 0x4007d020;
            private const uint ClockControl = 0x4007d08c, Destination = 0x20000000;
            private const uint I2CClock = 0x10101; // FIRC / 2 = 48 MHz
            private const uint Base = 0x40023000, Control = Base, Timing = Base + 4, Filter = Base + 8;
            private const uint Status = Base + 0xc, Interrupts = Base + 0x10, TxFifo = Base + 0x14;
            private const uint RxFifo = Base + 0x18, Data = Base + 0x1c, Timeout = Base + 0x24;
            private const uint RxReady = 1, TxReady = 2, StopFlag = 0x10, Nack = 0x40, OperationError = 1 << 11, BusBusy = 0x10000;

            private readonly IBusController bus;
            private readonly YuntuI2C controller;
            private readonly YuntuI2C peer;
            private readonly YuntuI2CTestTarget target;
            private readonly YuntuI2CTestTarget lowTenBitTarget, highTenBitTarget;
        }
    }
}

namespace Antmicro.Renode.Peripherals.I2C
{
    public sealed class YuntuI2CTestTarget : II2CPeripheral
    {
        public YuntuI2CTestTarget() => Reset();

        public uint Transmissions { get; private set; }
        public uint ReadRequests { get; private set; }
        public byte Peek(byte address) => contents[address];

        public void Write(byte[] data)
        {
            if(data.Length == 0) return;
            pointer = data[0];
            for(var i = 1; i < data.Length; i++)
            {
                contents[pointer++] = data[i];
            }
        }

        public byte[] Read(int count = 1)
        {
            ReadRequests++;
            var bytes = new byte[count];
            for(var i = 0; i < count; i++)
            {
                bytes[i] = contents[pointer++];
            }
            return bytes;
        }

        public void FinishTransmission() => Transmissions++;

        public void Reset()
        {
            pointer = 0;
            Transmissions = 0;
            ReadRequests = 0;
            for(var i = 0; i < contents.Length; i++)
            {
                contents[i] = (byte)i;
            }
        }

        private byte pointer;
        private readonly byte[] contents = new byte[256];
    }
}
