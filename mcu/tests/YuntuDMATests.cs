using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDMATests
    {
        public static void CheckYuntuGPIOEdgeDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGPIOEdges(), "GPIO DMA requests verified");

        public static void CheckYuntuGPIOFilterDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGPIOFilter(), "GPIO digital filter qualifies PDIR, IRQ and DMA");

        public static void CheckYuntuGPIOFilterPLL(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGPIOFilterPLL(), "GPIO filter preserves the fractional PLL rate through its IPC gate");

        public static void CheckYuntuGPIOFilterFromCPU(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGPIOFilterFromCPU(), "GPIO filter deadline follows guest pad changes");

        public static void CheckYuntuGPIOStoreMultipleToggle(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGPIOStoreMultipleToggle(), "guest STMIA toggles the GPIO output once");

        public static void CheckYuntuGPIOGuestGateFault(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGPIOGuestGateFault(), "GPIO guest access faults with IPC17 closed and succeeds after reopening");

        public static void CheckYuntuAlwaysOnDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckAlwaysOn(), "Both always-on DMA sources verified");

        public static void CheckYuntuDMAReload(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDescriptorReload(), "DMA RAM descriptor reload verified");

        public static void CheckYuntuDMAReloadRequestArrival(this IMachine machine)
            => Check(machine, fixture => fixture.CheckReloadRequestArrival(), "DMA reload deadline applies to newly arriving requests");

        public static void CheckYuntuDMAReloadBusPhase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckReloadBusPhase(), "DMA preserves clock phase across reload and bandwidth waits");

        public static void CheckYuntuDMAIndependentReloads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckIndependentReloadDeadlines(), "DMA descriptor reload deadlines are independent");

        public static void CheckYuntuDMAIndependentRepeats(this IMachine machine)
            => Check(machine, fixture => fixture.CheckIndependentRepeatDeadlines(), "DMA repeated request deadlines are independent");

        public static void CheckYuntuDMAClockControl(this IMachine machine)
            => Check(machine, fixture => fixture.CheckClockControl(), "DMA IPC clock and reset verified");

        public static void CheckYuntuDMAMirror(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMirror(), "DMA mirror shares START, completion flags, IRQ and IPC8 gating");

        public static void CheckYuntuDMAGuestStatusReads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestStatusReads(), "DMA guest reads follow half and full completion in both windows");

        public static void CheckYuntuDMAGuestGateFault(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDMAGuestGateFault(), "DMA guest access faults with IPC8 closed and succeeds after reopening");

        public static void CheckYuntuDMAGateFromCPU(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGateFromCPU(), "DMA reload deadline follows the guest IPC write");

        public static void CheckYuntuDMASelfLink(this IMachine machine)
            => Check(machine, fixture => fixture.CheckSelfLinkArbitration(), "DMA self-link arbitration verified");

        public static void CheckYuntuDMACyclicLinks(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCyclicLinks(), "DMA cyclic links allow virtual time to advance");

        public static void CheckYuntuDMAMinorAndMajorLinks(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMinorAndMajorLinks(), "DMA minor and major links fire at their respective completions");

        public static void CheckYuntuDMACancel(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCancel(), "DMA cancellation verified");

        public static void CheckYuntuDMAResetDuringCancellation(this IMachine machine)
            => Check(machine, fixture => fixture.CheckResetDuringCancellation(), "DMA reset during cancellation verified");

        public static void CheckYuntuDMAErrors(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDescriptorErrors(), "DMA descriptor errors and pause verified");

        public static void CheckYuntuDMAInterruptTiming(this IMachine machine)
            => Check(machine, fixture => fixture.CheckInterruptTiming(), "DMA completion and error IRQs follow guest writes in both windows");

        public static void CheckYuntuDMABandwidth(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBandwidth(), "DMA bandwidth waits verified");

        public static void CheckYuntuDMAGuestRequestRelease(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestRequestRelease(GuestRequestAdmission.PauseRelease), "DMA bandwidth deadline follows the guest SDK request release");

        public static void CheckYuntuDMAGuestRequestEnable(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestRequestRelease(GuestRequestAdmission.Enable), "DMA bandwidth deadline follows the guest REQEN write");

        public static void CheckYuntuDMAGuestRequestMux(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestRequestRelease(GuestRequestAdmission.Mux), "DMA bandwidth deadline follows the guest CHMUX byte write");

        public static void CheckYuntuDMAStoreMultiple(this IMachine machine)
            => Check(machine, fixture => fixture.CheckStoreMultiple(), "guest STMIA admits each DMA transfer once");

        public static void CheckYuntuDMATransactionInitiator(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTransactionInitiator(), "DMA bus initiator survives guest software START");

        public static void CheckYuntuDMAGuestBusErrors(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestBusErrors(), "DMA bus errors stay with DMA after guest software START");

        public static void CheckYuntuDMAFractionalCoreClock(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFractionalCoreClock(), "DMA preserves fractional CORE_CLK deadlines");

        public static void CheckYuntuDMASimultaneousSPIRequests(this IMachine machine)
            => Check(machine, fixture => fixture.CheckSimultaneousSPIRequests(), "DMA arbitrates simultaneous SPI requests together");

        public static void CheckYuntuDMALowPowerEntry(this IMachine machine)
            => Check(machine, fixture => fixture.CheckLowPowerEntry(), "DMA finishes the active transfer before low-power entry");

        public static void CheckYuntuDMABursts(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBursts(), "DMA burst sizes and strides verified");

        public static void CheckYuntuDMARepeatedRequests(this IMachine machine)
            => Check(machine, fixture => fixture.CheckRepeatedRequests(), "DMA repeated hardware requests verified");

        private static void Check(IMachine machine, Action<DMAFixture> checks, string marker)
        {
            Environment.ExitCode = 1;
            checks(new DMAFixture(machine));
            Console.WriteLine(marker);
            Environment.ExitCode = 0;
        }

        private enum GuestRequestAdmission
        {
            PauseRelease,
            Enable,
            Mux,
        }

        private sealed class DMAFixture
        {
            public DMAFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                dma = (YuntuDMA)machine["sysbus.dma"];
            }

            public void CheckDescriptorReload()
            {
                Write(DMAClockGate, 1);
                const uint source = 0x20002100, destination = 0x20002200;
                const uint secondDescriptor = 0x20002300, thirdDescriptor = secondDescriptor + 0x20;
                const uint wordTransfers = 0x02020004, byteToWord = 0x00020001;
                const uint request = 54, reload = 1u << 6, irqOnDone = 1u << 15, disableRequests = 1u << 3;
                const uint errors = 0x4000800c, errorEnable = 0x40008010, errorStatus = 0x40008014;

                Write(source, 0x11001100);
                Write(source + 4, 0x22112211);
                Write(source + 0x20, 0x44332211);
                Write(source + 0x40, 0xaabbccdd);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                Write(destination + 0x20, Untouched);
                Write(destination + 0x40, Untouched);

                WriteDescriptor(Descriptor, source, destination, wordTransfers, 2, secondDescriptor, irqOnDone | reload);
                WriteDescriptor(secondDescriptor, source + 0x20, destination + 0x20, byteToWord, 1,
                    thirdDescriptor, irqOnDone | reload);
                WriteDescriptor(thirdDescriptor, source + 0x40, destination + 0x40, wordTransfers, 1,
                    0, irqOnDone | disableRequests);
                Write(Selector, request);
                Write(RequestEnable, 1);

                dma.PulseRequest((int)request);
                Expect(Read(destination) == 0x11001100 && Read(destination + 4) == Untouched,
                    "one request transfers one word from the initial descriptor");
                Expect(Read(Descriptor) == source + 4 && Read(Complete) == 0 && Read(Done) == 0,
                    "reload waits until all the initial descriptor's minor loops have completed");

                dma.PulseRequest((int)request);
                Expect(Read(destination + 4) == 0x22112211 && Read(destination + 0x20) == Untouched,
                    "the second request completes the initial descriptor and does not transfer the next one");
                Expect(Read(Descriptor) == source + 0x20 && Read(Descriptor + 4) == byteToWord &&
                    Read(Descriptor + 0x10) == destination + 0x20 && Read(Descriptor + 0x18) == thirdDescriptor,
                    "RAM reload replaces the complete channel configuration");
                Expect(Read(Complete) == 1 && DMACompletionIRQ && Read(Done) == 0 && Read(RequestEnable) == 1,
                    "the completed descriptor signals IRQ while the replacement configuration is visible");
                Write(Complete, 1);

                dma.PulseRequest((int)request);
                RunFor(167); // Eight cycles of the 48 MHz reset CORE_CLK, rounded up.
                Expect(Read(destination + 0x20) == 0x44332211 && Read(destination + 0x40) == Untouched,
                    "the next request applies the new byte-to-word transfer configuration");
                Expect(Read(Descriptor) == source + 0x40 && Read(Complete) == 1 && Read(Done) == 0,
                    "the second descriptor reloads the third");
                Write(Complete, 1);

                dma.PulseRequest((int)request);
                RunFor(167);
                Expect(Read(destination + 0x40) == 0xaabbccdd && Read(Done) == 1 &&
                    Read(Complete) == 1 && Read(RequestEnable) == 0,
                    "the final descriptor completes and disables its request");
                Write(Done, 1);
                Write(Complete, 1);
                Write(errorEnable, 1);

                Write(destination, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, secondDescriptor + 4, irqOnDone | reload);
                Write(RequestEnable, 1);
                dma.PulseRequest((int)request);
                Expect(Read(destination) == 0x11001100 && Read(Descriptor) == source + 4,
                    "the completed data transfer survives a failure of the subsequent reload");
                Expect(Read(Descriptor + 0x18) == secondDescriptor + 4 && Read(Descriptor + 0x14) == 4,
                    "a misaligned reload does not replace configuration and the trigger count reaches zero");
                Expect(Read(errors) == 1 && (Read(errorStatus) & 0x70f) == (1u << 10) && dma.ErrorIRQ.IsSet,
                    "misaligned CTS generates the DMA reload address error");
                Expect(!DMACompletionIRQ && Read(Done) == 0, "a failed reload does not signal chain completion");

                Write(RequestEnable, 0);
                Write(errors, 1);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                Write(destination + 8, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 2, secondDescriptor + 4,
                    irqOnDone | reload | disableRequests);
                Write(RequestEnable, 1);
                dma.PulseRequest((int)request);
                Expect(Read(destination) == 0x11001100 && Read(destination + 4) == Untouched && Read(RequestEnable) == 1,
                    "DREQ keeps the hardware request enabled until the terminal trigger");
                dma.SetRequest((int)request, true);
                Expect(Read(destination + 4) == 0x22112211 && Read(Descriptor + 0x14) == 4
                    && Read(errorStatus) == 0x80000400 && Read(RequestStatus) == 1,
                    "the terminal trigger finishes the data, reaches TCNT zero and faults reloading with the input held");
                RunFor(2_000);
                Expect(Read(errorStatus) == 0x80000400 && Read(errors) == 1 && dma.ErrorIRQ.IsSet,
                    $"DREQ preserves the reload error against a held request, ERS=0x{Read(errorStatus):x}");
                Expect(Read(RequestEnable) == 0 && Read(RequestStatus) == 1 && Read(destination + 8) == Untouched
                    && Read(Done) == 0 && Read(Complete) == 0 && !DMACompletionIRQ,
                    "a terminal reload fault disables further hardware service without signaling completion");
                dma.SetRequest((int)request, false);
                Write(errors, 1);

                Write(Selector, 62);
                Write(source, 1);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, secondDescriptor, reload);
                WriteDescriptor(secondDescriptor, source, destination, wordTransfers, 1, secondDescriptor, reload);
                Write(RequestEnable, 1);
                Expect(Read(destination) == 1, "an asserted request performs the first transfer without hanging on a circular list");
                Write(source, 2);
                RunFor(1);
                Expect(Read(destination) == 1, "reload gives the CPU time before re-servicing a held request");
                RunFor(1000);
                Expect(Read(destination) == 2, "circular reload resumes while the request remains asserted");
                Write(RequestEnable, 0);
                Write(source, 3);
                RunFor(1000);
                Expect(Read(destination) == 2, "the CPU can disable a circular chain between transfers");

                CheckSoftwareStartFromReload();
                CheckQueuedPulseFromReload();
                CheckResetDuringReload();
                CheckClockGateDuringReload();

                void CheckSoftwareStartFromReload()
                {
                    const uint startFlag = 1;
                    const ulong softwareStart = Control + 0x20, systemClock = 0x4007c000;

                    Write(systemClock, 3); // 12 MHz SIRC.
                    Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                    Write(Selector, 0);
                    Write(destination, Untouched);
                    Write(destination + 4, Untouched);
                    Write(destination + 8, Untouched);
                    Write(destination + 12, Untouched);
                    Write(source + 0x24, 0x55667788);
                    WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, secondDescriptor, reload);
                    WriteDescriptor(secondDescriptor, source + 0x20, destination + 4, wordTransfers, 2, thirdDescriptor, reload | startFlag);
                    WriteDescriptor(thirdDescriptor, source + 0x40, destination + 12, wordTransfers, 1, 0, 0);

                    Write(softwareStart, 1);
                    Expect(Read(destination) == 3 && Read(destination + 4) == Untouched && Read(RequestEnable) == 0,
                        "a software request completes the initial descriptor with hardware requests disabled");
                    Expect(Read(softwareStart) == 1 && (Read(Descriptor + 0x1c) & 7) == startFlag,
                        "the incoming descriptor queues its START during the reload wait");
                    RunFor(3_000);
                    Write(DMAClockGate, 0);
                    RunFor(10_000);
                    Write(DMAClockGate, 1);
                    RunFor(4_999);
                    Expect(Read(destination + 4) == Untouched, "the reloaded START waits for the remaining active fetch cycles");
                    RunFor(1);
                    Expect(Read(destination + 4) == 0x44332211 && Read(destination + 8) == Untouched && Read(softwareStart) == 0
                        && Read(Descriptor + 0x14) == 0x10004,
                        "START in RAM triggers one minor loop without requiring a hardware or software request");
                    Write(softwareStart, 1);
                    Expect(Read(destination + 8) == 0x55667788 && Read(destination + 12) == Untouched && Read(softwareStart) == 0,
                        "the next descriptor without START waits for a new request");
                    Write(softwareStart, 1);
                    RunFor(8_000); // The new software START also waits eight cycles at 1 MHz.
                    Expect(Read(destination + 12) == 0xaabbccdd && Read(Done) == 1,
                        "the last descriptor runs when software explicitly starts it");
                }

                void CheckQueuedPulseFromReload()
                {
                    const uint fourCycles = 2u << 4;
                    Write(Done, 1);
                    Write(Complete, 1);
                    Write(destination, Untouched);
                    Write(destination + 4, Untouched);
                    Write(destination + 8, Untouched);
                    WriteDescriptor(Descriptor, source + 4, destination, wordTransfers, 1, secondDescriptor,
                        reload | irqOnDone | fourCycles);
                    WriteDescriptor(secondDescriptor, source + 0x40, destination + 4, wordTransfers, 1, 0,
                        irqOnDone | disableRequests);
                    Write(Selector, request);
                    Write(RequestEnable, 1);

                    dma.PulseRequest((int)request);
                    RunFor(1_000);
                    dma.PulseRequest((int)request);
                    Expect(Read(RequestStatus) == 1 && Read(destination) == Untouched,
                        "a second pulse queues during the predecessor's bandwidth wait");
                    RunFor(7_000);
                    Expect(Read(destination) == 0x22112211 && Read(Complete) == 1 && Read(Done) == 0 &&
                        Read(destination + 4) == Untouched && Read(RequestStatus) == 1,
                        "retiring the predecessor leaves the pulse queued during RAM reload");
                    RunFor(7_999);
                    Expect(Read(destination + 4) == Untouched && Read(RequestStatus) == 1,
                        "the queued pulse cannot bypass the descriptor reload wait");
                    RunFor(1);
                    Expect(Read(destination + 4) == 0xaabbccdd && Read(destination + 8) == Untouched && Read(Done) == 1 &&
                        Read(RequestStatus) == 0 && Read(RequestEnable) == 0,
                        "the queued pulse runs the reloaded descriptor once and its DREQ clears REQEN");
                }

                void CheckResetDuringReload()
                {
                    const uint reloadAddress = 0x50000000;
                    const ulong softwareStart = Control + 0x20;
                    var reads = 0;
                    var resetOnRead = 0;
                    var faultOnReset = false;
                    bus.Register(new WriteObserver(_ => { }, () =>
                    {
                        reads++;
                        if(reads == resetOnRead)
                        {
                            Write(DMAClockGate, 3);
                            if(faultOnReset)
                            {
                                throw new BusAccessException(BusAccessError.GenericError);
                            }
                        }
                        return 0xa1b2c3d4;
                    }), new BusRangeRegistration(reloadAddress, 32));

                    CheckResetAtRead(3);
                    CheckResetAtRead(8);
                    CheckResetAtRead(3, busFault: true);

                    void CheckResetAtRead(int transferWord, bool busFault = false)
                    {
                        reads = 0;
                        resetOnRead = transferWord;
                        faultOnReset = busFault;
                        Write(Complete, 1);
                        Write(destination, Untouched);
                        Write(Selector, request);
                        Write(RequestEnable, 1);
                        WriteDescriptor(Descriptor, source + 0x40, destination, wordTransfers, 1, reloadAddress,
                            reload | irqOnDone);
                        Write(softwareStart, 1);
                        Expect(Read(destination) == 0xaabbccdd && reads == transferWord,
                            "IPC reset interrupts the descriptor fetch while preserving the preceding data write");
                        Expect(Read(Control) == 0x3000 && Read(Descriptor) == 0 && Read(Descriptor + 0x1c) == 0 &&
                            Read(Done) == 0 && Read(Complete) == 0 && Read(errors) == 0 && Read(RequestEnable) == 0 &&
                            !DMACompletionIRQ && !dma.ErrorIRQ.IsSet,
                            "the interrupted fetch cannot restore descriptor state, flags or IRQ after reset");
                        Write(DMAClockGate, 1);
                        RunFor(10_000);
                        Expect(reads == transferWord && Read(Descriptor) == 0 && Read(Complete) == 0,
                            "releasing IPC reset does not resume the interrupted fetch");
                    }
                }

                void CheckClockGateDuringReload()
                {
                    const uint reloadAddress = 0x50000100, active = 1u << 31;
                    const uint firstValue = 0x13579bdf, nextValue = 0xaabbccdd;
                    const uint sourceBusError = 1u << 9, validError = 1u << 31;
                    var nextDescriptor = new uint[]
                    {
                        source + 0x40, byteToWord, 4, 0,
                        destination + 8, 0x10004, 0, (1u << 16) | irqOnDone | disableRequests,
                    };
                    var wordsRead = 0;
                    var gateAfterWord = 0;
                    var queueSuccessor = false;
                    var sleepOnGate = false;
                    var faultOnWord = 0;
                    var power = (YuntuPowerController)machine["sysbus.pcu"];
                    var scu = (YuntuSystemClock)machine["sysbus.scu"];
                    for(var index = 0; index < nextDescriptor.Length; index++)
                    {
                        var wordIndex = index;
                        bus.Register(new WriteObserver(_ => { }, () =>
                        {
                            Expect(wordIndex == wordsRead, "the descriptor fetch reads each word once in address order");
                            ExpectPredecessor();
                            wordsRead++;
                            if(wordsRead == gateAfterWord)
                            {
                                if(queueSuccessor)
                                {
                                    dma.PulseRequest((int)request);
                                }
                                if(sleepOnGate)
                                {
                                    power.OnGPIO(0, true);
                                }
                                Write(DMAClockGate, 0);
                                if(sleepOnGate)
                                {
                                    Expect(scu.FastBusFrequency != 0, "the PCU waits for the descriptor access to return");
                                }
                            }
                            if(wordsRead == faultOnWord)
                            {
                                throw new BusAccessException(BusAccessError.GenericError);
                            }
                            return nextDescriptor[wordIndex];
                        }), new BusRangeRegistration(reloadAddress + (uint)index * sizeof(uint), sizeof(uint)));
                    }

                    sleepOnGate = true;
                    CheckResume(3);
                    sleepOnGate = false;
                    CheckResume(8);

                    StartGatedReload(3, pendingRequest: true);
                    Write(DMAClockGate, 3);
                    Expect(Read(Control) == 0x3000 && Read(Descriptor) == 0 && Read(Descriptor + 0x1c) == 0 &&
                        Read(Complete) == 0 && Read(RequestStatus) == 0 && !DMACompletionIRQ,
                        "IPC reset discards the partial fetch and its queued hardware request");
                    Write(DMAClockGate, 1);
                    RunFor(10_000);
                    Expect(wordsRead == 3 && Read(destination) == firstValue && Read(destination + 8) == Untouched,
                        "releasing reset cannot resume the discarded fetch or undo the preceding write");

                    StartGatedReload(3, faultAfterReopen: true);
                    Write(DMAClockGate, 1);
                    Expect(wordsRead == 4 && (Read(Control) & active) == 0 && Read(Descriptor) == source + 4 &&
                        Read(Descriptor + 0x18) == reloadAddress && Read(destination + 8) == Untouched,
                        "an error during the resumed fetch stops it without publishing a partial descriptor");
                    Expect(Read(errors) == 1 && Read(errorStatus) == (validError | sourceBusError) && dma.ErrorIRQ.IsSet &&
                        Read(Complete) == 0 && Read(Done) == 0 && !DMACompletionIRQ,
                        "the resumed read reports SBE without signaling completion");

                    void CheckResume(int gateWord)
                    {
                        StartGatedReload(gateWord, pendingRequest: true);
                        if(sleepOnGate)
                        {
                            Expect(scu.FastBusFrequency == 0 && !power.IsPowerDown, "the gated fetch allows DeepSleep after the access returns");
                            power.OnGPIO(0, false);
                            Expect(scu.FastBusFrequency != 0 && wordsRead == gateWord, "waking the PCU leaves the DMA suspended behind its IPC gate");
                        }
                        Write(DMAClockGate, 1);
                        Expect(wordsRead == nextDescriptor.Length && (Read(Control) & active) == 0,
                            "reopening the gate completes the remaining descriptor reads and releases the grant");
                        for(var index = 0; index < nextDescriptor.Length; index++)
                        {
                            Expect(Read(Descriptor + (uint)index * sizeof(uint)) == nextDescriptor[index],
                                "the full replacement CTS becomes visible together");
                        }
                        Expect(Read(Complete) == 1 && DMACompletionIRQ && Read(Done) == 0 && Read(RequestStatus) == 1,
                            "publishing the descriptor signals predecessor completion and preserves the queued pulse");
                        RunFor(7_999);
                        Expect(Read(destination + 8) == Untouched && Read(RequestStatus) == 1,
                            "the next request waits for the normal eight-cycle reload delay");
                        RunFor(1);
                        Expect(wordsRead == nextDescriptor.Length && Read(destination + 8) == nextValue &&
                            Read(Done) == 1 && Read(RequestStatus) == 0 && Read(RequestEnable) == 0,
                            "the saved pulse runs exactly one successor transfer after the reload delay");
                    }

                    void StartGatedReload(int gateWord, bool pendingRequest = false, bool faultAfterReopen = false)
                    {
                        wordsRead = 0;
                        gateAfterWord = gateWord;
                        queueSuccessor = pendingRequest;
                        faultOnWord = faultAfterReopen ? gateWord + 1 : 0;
                        Write(RequestEnable, 0);
                        Write(Done, 1);
                        Write(Complete, 1);
                        Write(errors, 1);
                        Write(errorEnable, 1);
                        Write(source, firstValue);
                        Write(source + 0x40, nextValue);
                        Write(destination, Untouched);
                        Write(destination + 8, Untouched);
                        WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, reloadAddress, reload | irqOnDone);
                        Write(Selector, request);
                        Write(RequestEnable, 1);
                        dma.PulseRequest((int)request);
                        Expect(Read(DMAClockGate) == 0 && wordsRead == gateWord,
                            "closing IPC.CLKEN stops descriptor reads at the completed word");
                        ExpectPredecessor();
                        RunFor(10_000);
                        Expect(wordsRead == gateWord && Read(RequestStatus) == (pendingRequest ? 1u : 0u),
                            "no descriptor reads or queued grant advance with IPC.CLKEN closed");
                        ExpectPredecessor();
                    }

                    void ExpectPredecessor()
                    {
                        Expect((Read(Control) & active) != 0 && (Read(Descriptor + 0x1c) & 4) != 0 &&
                            Read(Descriptor) == source + 4 && Read(Descriptor + 4) == wordTransfers &&
                            Read(Descriptor + 0x10) == destination + 4 && Read(Descriptor + 0x18) == reloadAddress,
                            "the active grant and predecessor CTS stay visible until the entire fetch completes");
                        Expect(Read(destination) == firstValue && Read(destination + 8) == Untouched &&
                            Read(Complete) == 0 && Read(Done) == 0 && !DMACompletionIRQ,
                            "the preceding data write survives without an early completion interrupt");
                    }
                }
            }

            public void CheckReloadRequestArrival()
            {
                const ulong softwareStart = Control + 0x20, systemClock = 0x4007c000;
                const uint source = 0x20002100, destination = 0x20002200, nextDescriptor = 0x20002300;
                const uint successorDestination = 0x50000200, predecessorValue = 0x13572468, successorValue = 0x24681357;
                const uint wordTransfers = 0x02020004, reload = 1u << 6, doneInterrupt = 1u << 15, disableRequests = 1u << 3;
                const int request = 54;
                var successorWrites = 0;
                var successorWord = Untouched;
                bus.Register(new WriteObserver(value =>
                {
                    successorWrites++;
                    successorWord = value;
                }), new BusRangeRegistration(successorDestination, 4));

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core and 250 kHz fast bus.
                Write(DMAClockGate, 1);
                Write(source, predecessorValue);
                Write(source + 4, successorValue);
                Write(destination, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, nextDescriptor, reload | doneInterrupt);
                WriteDescriptor(nextDescriptor, source + 4, successorDestination, wordTransfers, 1, 0, doneInterrupt | disableRequests);
                Write(Selector, request);
                Write(RequestEnable, 1);
                Write(softwareStart, 1);
                Expect(Read(destination) == predecessorValue && Read(Descriptor + 0x10) == successorDestination
                    && Read(Complete) == 1 && DMACompletionIRQ && Read(Done) == 0 && Read(RequestStatus) == 0
                    && Read(softwareStart) == 0 && successorWrites == 0,
                    "the predecessor publishes the replacement without a successor request");
                Write(Complete, 1);

                RunFor(3_000);
                dma.PulseRequest(request);
                Expect(successorWrites == 0 && Read(RequestStatus) == 1 && Read(Complete) == 0,
                    "a DMA pulse arriving during the reload window stays pending");
                RunFor(4_999);
                Expect(successorWrites == 0 && Read(RequestStatus) == 1 && !DMACompletionIRQ,
                    "the successor remains pending one nanosecond before the predecessor's reload deadline");
                RunFor(1);
                Expect(successorWrites == 1 && successorWord == successorValue && Read(RequestStatus) == 0
                    && Read(RequestEnable) == 0 && Read(Done) == 1 && Read(Complete) == 1 && DMACompletionIRQ,
                    "the successor commits once at the predecessor's reload deadline and applies DREQ");
                RunFor(8_000);
                Expect(successorWrites == 1 && Read(destination) == predecessorValue,
                    "the successor consumes the pulse without repeating either transfer");
            }

            public void CheckReloadBusPhase()
            {
                const ulong systemClock = 0x4007c000;
                const uint source = 0x20002100, destination = 0x20002200, nextDescriptor = 0x20002300;
                const uint wordTransfers = 0x02020004, reload = 1u << 6, disableRequests = 1u << 3;
                const uint fourCycles = 2u << 4, eightCycles = 3u << 4;
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x00000300); // Core at 12 MHz, fast bus at 3 MHz.
                Write(source, 1);
                Write(source + 4, 2);

                StartChain(0, fourCycles);
                RunFor(667);
                Expect(Read(destination) == 1 && Read(Descriptor) == source + 8,
                    "the successor reads its word after eight reload cycles");
                RunFor(332);
                Expect(Read(destination + 4) == Untouched, "the successor write still waits at 999 ns");
                RunFor(1);
                Expect(Read(destination + 4) == 2 && Read(Done) == 0,
                    "eight reload cycles and four bus cycles place the successor write at 1000 ns");
                RunFor(333);
                Expect(Read(Done) == 0, "the final bus wait is still pending at 1333 ns");
                RunFor(1);
                Expect(Read(Done) == 1, "the successor retires after sixteen cycles at 1334 ns");

                StartChain(eightCycles, 0);
                RunFor(667);
                Expect(Read(destination) == 1, "the predecessor writes after eight bus cycles");
                RunFor(667);
                Expect(Read(Descriptor + 0x18) == 0 && Read(Done) == 0,
                    "the successor descriptor is loaded after sixteen bus cycles");
                RunFor(665);
                Expect(Read(destination + 4) == Untouched, "the reload is still pending at 1999 ns");
                RunFor(1);
                Expect(Read(destination + 4) == 2 && Read(Done) == 1,
                    "sixteen bus cycles and eight reload cycles place the successor write at 2000 ns");

                CheckGateAtExpiry(0, fourCycles, 667, 1_000);
                CheckGateAtExpiry(eightCycles, 0, 1_334, 2_000);

                void CheckGateAtExpiry(uint firstStall, uint secondStall, ulong gateAt, ulong writeAt)
                {
                    // FIRC startup precedes the DMA callbacks at the same tick. CORE_CLK stays on SIRC.
                    const ulong fircControl = systemClock + 0x10;
                    var clock = (YuntuSystemClock)machine["sysbus.scu"];
                    Write(fircControl, 0);
                    Write(fircControl, 1);
                    RunFor(3_000 - gateAt);
                    clock.ClockChanged += CloseGate;
                    try
                    {
                        StartChain(firstStall, secondStall);
                        RunFor(gateAt);
                    }
                    finally
                    {
                        clock.ClockChanged -= CloseGate;
                    }
                    Expect(Read(DMAClockGate) == 0 && Read(Descriptor) == source + 4 &&
                        Read(Descriptor + 0x18) == (firstStall == 0 ? 0 : nextDescriptor),
                        $"IPC8 closes before the queued DMA callback runs at {gateAt} ns");
                    RunFor(1_000);
                    Write(DMAClockGate, 1);
                    Expect(Read(Descriptor + 0x18) == 0 && Read(Descriptor) == (firstStall == 0 ? source + 8 : source + 4),
                        "reopening IPC8 releases exactly the expired wait");
                    RunFor(writeAt - gateAt - 1);
                    Expect(Read(destination + 4) == Untouched, "the gated successor write is still pending one tick early");
                    RunFor(1);
                    Expect(Read(destination + 4) == 2, $"the gated successor writes at {writeAt} ns of active clock");

                    void CloseGate() => Write(DMAClockGate, 0);
                }

                void StartChain(uint firstStall, uint secondStall)
                {
                    Write(DMAClockGate, 3);
                    Write(DMAClockGate, 1);
                    Write(destination, Untouched);
                    Write(destination + 4, Untouched);
                    WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, nextDescriptor, reload | firstStall);
                    WriteDescriptor(nextDescriptor, source + 4, destination + 4, wordTransfers, 1, 0, disableRequests | secondStall);
                    Write(Selector, 62);
                    Write(RequestEnable, 1);
                }
            }

            public void CheckIndependentReloadDeadlines()
            {
                const uint source = 0x20002100, destination = 0x20002200, reloadDescriptors = 0x20002300;
                const uint predecessorValue = 0x13570000, successorValue = 0x24680000, wordTransfers = 0x02020004;
                const uint reload = 1u << 6, irqOnDone = 1u << 15, start = 1;
                const ulong softwareStart = Control + 0x20, systemClock = 0x4007c000;
                const ulong firstSuccessor = destination + 4, secondSuccessor = destination + 12;

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core and 250 kHz fast bus.
                Write(DMAClockGate, 1);
                CheckStaggeredReloads(pauseClock: false);
                CheckStaggeredReloads(pauseClock: true);

                PrepareStaggeredReloads();
                RunFor(1_500);
                Write(systemClock + 4, 0x00050300); // Switch to 2 MHz with fractional progress in both waits.
                CheckSuccessors(1_750, 1_500);
                Write(systemClock + 4, 0x000b0300);

                PrepareStaggeredReloads();
                RunFor(2_250);
                Write(DMAClockGate, 0);
                Expect(Read(softwareStart) == 3 && Read(firstSuccessor) == Untouched && Read(secondSuccessor) == Untouched,
                    "both descriptor grants are pending when the IPC gate closes before reset");
                Write(DMAClockGate, 3);
                Write(DMAClockGate, 1);
                RunFor(12_000);
                Expect(Read(softwareStart) == 0 && Read(Done) == 0 && Read(Complete) == 0 &&
                    Read(Descriptor) == 0 && Read(Descriptor + 0x20) == 0 &&
                    Read(firstSuccessor) == Untouched && Read(secondSuccessor) == Untouched,
                    "IPC reset clears both pending reload deadlines without running either successor");

                void CheckStaggeredReloads(bool pauseClock)
                {
                    PrepareStaggeredReloads();
                    if(pauseClock)
                    {
                        // Suspend both deadlines at 5.25 us of active CORE_CLK.
                        RunFor(2_250);
                        Write(DMAClockGate, 0);
                        RunFor(10_000);
                        Expect(Read(firstSuccessor) == Untouched && Read(secondSuccessor) == Untouched && Read(softwareStart) == 3,
                            "both pending deadlines keep their remaining time with CLKEN clear");
                        Write(DMAClockGate, 1);
                    }
                    CheckSuccessors(pauseClock ? 2_750u : 5_000u, 3_000);
                }

                void CheckSuccessors(ulong firstDelay, ulong secondDelay)
                {
                    RunFor(firstDelay - 1);
                    Expect(Read(firstSuccessor) == Untouched && Read(secondSuccessor) == Untouched && Read(Complete) == 0,
                        "neither successor runs before channel 0 reaches its own deadline");
                    RunFor(1);
                    Expect(Read(firstSuccessor) == successorValue && Read(secondSuccessor) == Untouched &&
                        Read(softwareStart) == 2 && Read(Done) == 1 && Read(Complete) == 1 &&
                        dma.Connections[0].IsSet && !dma.Connections[1].IsSet,
                        "channel 0 runs at its deadline while channel 1 still waits");
                    RunFor(secondDelay - 1);
                    Expect(Read(secondSuccessor) == Untouched && Read(softwareStart) == 2 && !dma.Connections[1].IsSet,
                        "channel 1 remains pending one nanosecond before its own deadline");
                    RunFor(1);
                    Expect(Read(firstSuccessor) == successorValue && Read(secondSuccessor) == successorValue + 1 &&
                        Read(softwareStart) == 0 && Read(Done) == 3 && Read(Complete) == 3 && dma.Connections[1].IsSet,
                        "channel 1 runs three core cycles after channel 0");
                }

                void PrepareStaggeredReloads()
                {
                    Write(Done, 3);
                    Write(Complete, 3);
                    for(var channel = 0u; channel < 2; channel++)
                    {
                        var offset = channel * 8;
                        var descriptorOffset = channel * 0x20;
                        Write(source + offset, predecessorValue + channel);
                        Write(source + offset + 4, successorValue + channel);
                        Write(destination + offset, Untouched);
                        Write(destination + offset + 4, Untouched);
                        WriteDescriptor(Descriptor + descriptorOffset, source + offset, destination + offset, wordTransfers,
                            1, reloadDescriptors + descriptorOffset, reload);
                        WriteDescriptor(reloadDescriptors + descriptorOffset, source + offset + 4, destination + offset + 4,
                            wordTransfers, 1, 0, start | irqOnDone);
                    }
                    Write(softwareStart, 1);
                    Expect(Read(destination) == predecessorValue && Read(Descriptor + 0x18) == 0 &&
                        Read(softwareStart) == 1 && Read(firstSuccessor) == Untouched,
                        "at 0 us channel 0 publishes its replacement and queues its START");
                    RunFor(3_000);
                    Write(softwareStart, 2);
                    Expect(Read(destination + 8) == predecessorValue + 1 && Read(Descriptor + 0x38) == 0 && Read(softwareStart) == 3 &&
                        Read(firstSuccessor) == Untouched && Read(secondSuccessor) == Untouched,
                        "at 3 us channel 1 publishes its replacement while channel 0 is still pending");
                }
            }

            public void CheckIndependentRepeatDeadlines()
            {
                const uint source = 0x20002100, traceAddress = 0x50000000, wordTransfers = 0x02020000;
                const uint firstValue = 0x13570000, secondValue = 0x24680000, alwaysOnSources = 62 | (63 << 8);
                const ulong secondDescriptor = Descriptor + 0x20, systemClock = 0x4007c000;
                var writes = new uint[4];
                var count = 0;
                bus.Register(new WriteObserver(value =>
                {
                    Expect(count < writes.Length, "DMA does not grant extra repeated requests");
                    writes[count++] = value;
                }), new BusRangeRegistration(traceAddress, 4));

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core and 250 kHz fast bus.
                Write(DMAClockGate, 1);
                Write(source, firstValue);
                Write(source + 4, secondValue);
                Write(Selector, alwaysOnSources);

                PrepareRequests();
                Write(RequestEnable, 1);
                Expect(count == 1 && writes[0] == firstValue && Read(Done) == 1,
                    "at 0 us channel 0 completes its initial grant and starts the repeat wait");
                RunFor(500);
                Expect(count == 1, "channel 0 has not repeated after half a clock cycle");
                Write(RequestEnable, 3);
                Expect(count == 2 && writes[1] == secondValue && Read(Done) == 3 && Read(RequestStatus) == 3,
                    "at 0.5 us channel 1 completes its initial grant and both requests stay asserted");
                RunFor(499);
                Expect(count == 2, "neither channel repeats before its own one-cycle wait");
                RunFor(1);
                Expect(count == 3 && writes[2] == firstValue && Read(RequestEnable) == 3,
                    "at 1 us channel 0 repeats while enabled channel 1 still waits");
                Write(RequestEnable, 2);
                RunFor(499);
                Expect(count == 3, "channel 1 still waits one nanosecond before 1.5 us");
                RunFor(1);
                Expect(count == 4 && writes[3] == secondValue, "at 1.5 us channel 1 repeats on its own deadline");

                PrepareRequests();
                Write(RequestEnable, 2);
                Expect(count == 1 && writes[0] == secondValue && Read(Done) == 2,
                    "channel 1 takes the first initial grant in the equal-deadline case");
                Write(RequestEnable, 3);
                Expect(count == 2 && writes[1] == firstValue && Read(Done) == 3,
                    "channel 0 takes its initial grant at the same virtual time as channel 1");
                RunFor(999);
                Expect(count == 2, "equal deadlines keep both channels waiting for the full cycle");
                RunFor(1);
                Expect(count == 4 && writes[2] == firstValue && writes[3] == secondValue,
                    "equal deadlines release both requests to arbitration in channel order");
                Write(RequestEnable, 0);

                void PrepareRequests()
                {
                    Write(RequestEnable, 0);
                    Write(Done, 3);
                    WriteDescriptor(Descriptor, source, traceAddress, wordTransfers, 1, 0, 0);
                    WriteDescriptor(secondDescriptor, source + 4, traceAddress, wordTransfers, 1, 0, 0);
                    Write(Descriptor + 0x14, 0x10000);
                    Write(secondDescriptor + 0x14, 0x10000);
                    count = 0;
                }
            }

            public void CheckMirror()
            {
                const ulong mirror = 0x800, softwareStart = Control + 0x20;
                const uint source = 0x20002100, wordTransfers = 0x02020004, doneInterrupt = 1u << 15;
                Expect(bus.WhatPeripheralIsAt(Descriptor + mirror - 1) == dma && bus.WhatPeripheralIsAt(Descriptor + mirror) != dma,
                    "the 1 KiB DMA mirror must end before the channel descriptors");
                Write(DMAClockGate, 1);
                bus.WriteByte(Selector + mirror + 1, 54);
                bus.WriteByte(Selector + 2, 55);
                Expect(Read(Selector) == (54u << 8 | 55u << 16) && bus.ReadByte(Selector + mirror + 2) == 55,
                    "byte writes in either window preserve adjacent CHMUX lanes");

                Write(source, 0x13579bdf);
                Write(source + 4, 0x2468ace0);
                WriteDescriptor(Descriptor, source, Destination, wordTransfers, 1, 0, doneInterrupt);
                Transfer(mirror, 0);
                Transfer(0, 4);
                CheckDMAGuestGateFault(RequestEnable + mirror);

                void Transfer(ulong window, uint offset)
                {
                    var other = mirror - window;
                    Write(Destination + offset, Untouched);
                    Write(Control + other, Pause);
                    bus.WriteWord(softwareStart + window, 1);
                    Expect(Read(softwareStart + other) == 1 && Read(Destination + offset) == Untouched,
                        "the opposite window sees the pending software request while DMA is paused");
                    Write(Control + window, 0);
                    Expect(Read(softwareStart + other) == 0 && Read(Destination + offset) == Read(source + offset) &&
                        Read(Descriptor) == source + offset + 4, "START consumes one word from the primary descriptor");
                    Expect(Read(Complete + other) == 1 && Read(Done + other) == 1 && DMACompletionIRQ,
                        "both completion flags and the channel IRQ follow the same transfer");
                    bus.WriteByte(Complete + other, 1);
                    Expect(Read(Complete + window) == 0 && !DMACompletionIRQ && Read(Done + window) == 1,
                        "acknowledging the IRQ through the opposite window preserves DONE");
                    Write(Done + other, 1);
                    Expect(Read(Done + window) == 0, "clearing DONE is visible in both windows");
                }
            }

            public void CheckGuestStatusReads()
            {
                const int channel = 9;
                const uint channelBit = 1u << channel, source = 0x20002100, entry = 0x20001000;
                const uint wordTransfers = 0x02020004, doneFlag = 2, disableRequest = 8;
                const uint csr = (1u << 15) | (1u << 14) | disableRequest;
                const ulong descriptor = Descriptor + channel * 0x20;
                const long counter = (long)(descriptor - Control) + 0x16, channelStatus = (long)(descriptor - Control) + 0x1c;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var irq = (GPIO)dma.Connections[channel];
                cpu.IsHalted = true;
                Write(DMAClockGate, 1);
                Write(source, 0x12345678);
                Write(source + 4, 0x90abcdef);
                WriteDescriptor(descriptor, source, Destination, wordTransfers, 2, 0, csr);
                Write(RequestEnable, channelBit);

                // Alternate the primary and PPU windows. Only the primary window contains TCNT and CSR.
                cpu.AssembleBlock(entry, $@"
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movs r1, #{channelBit >> 8}
lsls r2, r1, #8
ldrh.w r3, [r0, #0x818]
nop
strh.n r2, [r0, #0x20]
nop
ldrb.w r4, [r0, #0x809]
nop
ldr.n r5, [r0, #4]
nop
ldrh.w r6, [r0, #{counter}]
nop
strb.n r1, [r0, #9]
nop
ldrb.n r7, [r0, #9]
nop
strh.w r2, [r0, #0x820]
nop
ldrb.w r8, [r0, #5]
nop
ldr.w r9, [r0, #0x824]
nop
ldrh.w r10, [r0, #0x18]
nop
ldrh.w r11, [r0, #{channelStatus}]
nop
strb.w r1, [r0, #0x805]
nop
ldr.w r12, [r0, #0x804]
wfi
b .");
                cpu.PerformanceInMips = 10;
                cpu.SP = 0x20003000;
                cpu.PC = entry | 1;
                var reads = new List<(ulong Time, long Offset)>();
                var edges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                T RecordRead<T>(T value, long offset)
                {
                    reads.Add((machine.ClockSource.CurrentValue.Ticks - start, offset));
                    return value;
                }

                irq.AddStateChangedHook(RecordIRQ);
                bus.SetHookAfterPeripheralRead<uint>(dma, RecordRead);
                bus.SetHookAfterPeripheralRead<ushort>(dma, RecordRead);
                bus.SetHookAfterPeripheralRead<byte>(dma, RecordRead);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(5_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookAfterPeripheralRead<byte>(dma, null);
                    bus.SetHookAfterPeripheralRead<ushort>(dma, null);
                    bus.SetHookAfterPeripheralRead<uint>(dma, null);
                    irq.RemoveStateChangedHook(RecordIRQ);
                }

                var expected = new (ulong Time, long Offset, uint Value)[] {
                    (400, 0x18, channelBit), (800, 9, channelBit >> 8), (1_000, 4, 0), (1_200, counter, 1),
                    (1_600, 9, 0), (2_000, 5, channelBit >> 8), (2_200, 0x24, channelBit),
                    (2_400, 0x18, 0), (2_600, channelStatus, csr | doneFlag), (3_000, 4, 0),
                };
                Expect(reads.Count == expected.Length, $"unexpected channel 9 reads: {string.Join(", ", reads)}");
                for(var i = 0; i < expected.Length; i++)
                {
                    var (time, offset, value) = expected[i];
                    var observed = (uint)cpu.GetRegister(3 + i).RawValue;
                    Expect(reads[i] == (time, offset) && observed == value,
                        $"DMA R{3 + i}: expected {expected[i]}, observed {reads[i]} with 0x{observed:x}");
                }
                Expect(edges.Count == 4 && edges[0] == (600UL, true) && edges[1] == (1_400UL, false)
                    && edges[2] == (1_800UL, true) && edges[3] == (2_800UL, false),
                    $"DMA channel 9 IRQ must follow the two START and W1C pairs, observed {string.Join(", ", edges)}");
                Expect(Read(Destination) == Read(source) && Read(Destination + 4) == Read(source + 4)
                    && Read(Done) == channelBit, "both words arrive and the final W1C preserves DONE");
            }

            public void CheckClockControl()
            {
                const uint source = 0x20002100, destination = 0x20002200, nextDescriptor = 0x20002300;
                const uint request = 54, wordTransfers = 0x02020004, doneInterrupt = 1u << 15;
                const uint reload = 1u << 6;
                const ulong softwareStart = Control + 0x20;

                Write(source, 0x13579bdf);
                Write(source + 4, 0x2468ace0);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, doneInterrupt);
                Write(softwareStart, 1);
                RunFor(1000);
                Expect(Read(DMAClockGate) == 0 && Read(destination) == Untouched && !DMACompletionIRQ,
                    "the reset clock gate blocks software requests");
                Write(DMAClockGate, 1);
                Expect(Read(destination) == 0x13579bdf && Read(Done) == 1 && DMACompletionIRQ,
                    "opening the gate serves the pending software request");
                Write(Done, 1);
                Write(Complete, 1);

                Write(destination, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 2, 0, doneInterrupt);
                Write(Selector, request);
                Write(RequestEnable, 1);
                Write(DMAClockGate, 0);
                dma.PulseRequest((int)request);
                Write(DMAClockGate, 1);
                Expect(Read(destination) == Untouched && Read(RequestStatus) == 0,
                    "a pulse entirely within the gated interval is not sampled");

                Write(Control, Pause);
                dma.PulseRequest((int)request);
                Expect(Read(RequestStatus) == 1, "an enabled clock samples a pulse before the pause");
                Write(DMAClockGate, 0);
                Write(Control, 0);
                RunFor(1000);
                Expect(Read(destination) == Untouched && Read(RequestStatus) == 1,
                    "gating preserves the already sampled pulse");
                Write(DMAClockGate, 1);
                Expect(Read(destination) == 0x13579bdf && Read(destination + 4) == Untouched &&
                    Read(RequestStatus) == 0, "the retained pulse produces one minor transfer");

                Write(DMAClockGate, 0);
                dma.SetRequest((int)request, true);
                RunFor(1000);
                Expect(Read(destination + 4) == Untouched, "a held hardware level cannot transfer while gated");
                Write(DMAClockGate, 1);
                Expect(Read(destination + 4) == 0x2468ace0 && Read(Done) == 1 && DMACompletionIRQ,
                    "an asserted level is sampled when the gate reopens");
                Write(DMAClockGate, 3);
                Expect(Read(Control) == 0x3000 && Read(Done) == 0 && Read(Descriptor) == 0 && Read(Selector) == 0 &&
                    Read(RequestEnable) == 0 && !DMACompletionIRQ, "software reset clears the DMA controller and its output");
                Write(Descriptor, source);
                Write(softwareStart, 1);
                Expect(Read(Descriptor) == 0 && Read(Done) == 0, "the asserted reset holds the descriptor at its reset value");
                Write(DMAClockGate, 1);
                Expect(Read(destination + 4) == 0x2468ace0 && Read(Done) == 0, "release does not restart the old transfer");
                Write(destination, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, 0);
                Write(Selector, request);
                Write(RequestEnable, 1);
                Expect(Read(destination) == 0x13579bdf, "controller reset preserves a level held by the peripheral");
                dma.SetRequest((int)request, false);
                Write(RequestEnable, 0);
                Write(Done, 1);

                const ulong systemClock = 0x4007c000;
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // Core at 1 MHz, fast bus at 250 kHz.
                Write(source, 1);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, nextDescriptor, reload);
                WriteDescriptor(nextDescriptor, source, destination, wordTransfers, 1, nextDescriptor, reload);
                Write(Selector, 62);
                Write(RequestEnable, 1);
                Write(source, 2);
                RunFor(2250);
                Write(DMAClockGate, 0);
                RunFor(20_000);
                Expect(Read(destination) == 1, "clock gate pauses a circular descriptor reload");
                Write(DMAClockGate, 1);
                RunFor(5749);
                Expect(Read(destination) == 1, "the retained reload is still waiting one nanosecond before eight core cycles");
                RunFor(1);
                Expect(Read(destination) == 2, "the retained reload resumes after eight active core cycles");
                Write(DMAClockGate, 3);
                Write(source, 3);
                Write(DMAClockGate, 1);
                RunFor(10_000);
                Expect(Read(destination) == 2, "software reset cancels a pending reload");

                Write(systemClock + 4, 0x00000300); // Core at 12 MHz, fast bus at 3 MHz.
                const uint linkOnDone = 1u << 7; // Channel 0 links back to itself.
                CheckCircularReload(reload);
                Write(DMAClockGate, 3);
                Write(DMAClockGate, 1);
                CheckCircularReload(reload | linkOnDone);

                void CheckCircularReload(uint flags)
                {
                    Write(source, 10);
                    WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, nextDescriptor, flags);
                    WriteDescriptor(nextDescriptor, source, destination, wordTransfers, 1, nextDescriptor, flags);
                    Write(Selector, 62);
                    Write(RequestEnable, 1);
                    Expect(Read(destination) == 10, "the first descriptor transfers immediately");
                    // In the linked case only the completion link can start another transfer.
                    if((flags & linkOnDone) != 0) Write(RequestEnable, 0);

                    Write(source, 11);
                    RunFor(666);
                    Expect(Read(destination) == 10, "first reload is still pending at 666 ns");
                    RunFor(1);
                    Expect(Read(destination) == 11, "first reload transfers at 667 ns");
                    Write(source, 12);
                    RunFor(666);
                    Expect(Read(destination) == 11, "second reload is still pending at 1333 ns");
                    RunFor(1);
                    Expect(Read(destination) == 12, "second reload transfers at 1334 ns");
                    Write(source, 13);
                    RunFor(665);
                    Expect(Read(destination) == 12, "third reload is still pending at 1999 ns");
                    RunFor(1);
                    Expect(Read(destination) == 13,
                        $"third reload transfers at 2000 ns without cumulative rounding (CSR=0x{flags:x})");
                }
            }

            public void CheckGateFromCPU()
            {
                var cpu = (CortexM)machine["sysbus.cpu"];
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const uint source = 0x20002100, destination = 0x20002200, nextDescriptor = 0x20002300;
                const uint wordTransfers = 0x02020004, reload = 1u << 6, disableRequests = 1u << 3;
                const ulong systemClock = 0x4007c000;
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // Core at 1 MHz, fast bus at 250 kHz.
                Write(DMAClockGate, 1);
                Write(source, 1);
                Write(destination, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, nextDescriptor, reload);
                WriteDescriptor(nextDescriptor, source, destination, wordTransfers, 1, 0, disableRequests);
                Write(Selector, 62); // Always-on request.
                Write(RequestEnable, 1);
                Expect(Read(destination) == 1, "the initial descriptor transfers before the reload pause");
                Write(source, 2);
                RunFor(2250);
                Write(DMAClockGate, 0);
                RunFor(10_000);
                Expect(Read(destination) == 1, "the gate preserves 5750 ns of the pending reload");

                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(code, $@"
movw r0, #0x{DMAClockGate & 0xffff:x}
movt r0, #0x{DMAClockGate >> 16:x}
movw r1, #0x{destination & 0xffff:x}
movt r1, #0x{destination >> 16:x}
movw r2, #0x{observations & 0xffff:x}
movt r2, #0x{observations >> 16:x}
movs r3, #1
.rept 20
nop
.endr
str r3, [r0]
.rept 48
nop
.endr
ldr r4, [r1]
str r4, [r2]
.rept 14
nop
.endr
ldr r4, [r1]
str r4, [r2, #4]
b .
");
                Write(observations, Untouched);
                Write(observations + 4, Untouched);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Expect(Read(observations) == 1, "the guest sees the old word roughly 5 us after opening the gate");
                Expect(Read(observations + 4) == 2, "the guest sees the new word after the remaining 5750 ns of the DMA reload");
            }

            public void CheckSelfLinkArbitration()
            {
                const uint source = 0x20002100, traceAddress = 0x50000000, wordTransfers = 0x02020004;
                const ulong secondChannel = Descriptor + 0x20, softwareStart = Control + 0x20, halfComplete = Control + 8;
                const uint continuousLink = 1u << 9, doneInterrupt = 1u << 15, halfInterrupt = 1u << 14;
                const uint activeStatus = 1u << 31, activeFlag = 1u << 2;
                uint[] expected = Array.Empty<uint>();
                var received = 0;
                bus.Register(new WriteObserver(value =>
                {
                    Expect(received < expected.Length && value == expected[received],
                        $"word {received} has the expected arbitration order");
                    var channel = value == 5 ? 1u : 0u;
                    Expect((Read(Control) & 0x8f000000) == (activeStatus | (channel << 24)),
                        "CTRL identifies the active channel during the bus write");
                    Expect((Read(Descriptor + 0x20 * channel + 0x1c) & activeFlag) != 0 &&
                        (Read(Descriptor + 0x20 * (1 - channel) + 0x1c) & activeFlag) == 0,
                        "only the channel doing the bus write has CTS.CSR.ACTIVE set");
                    var halfPending = (Read(halfComplete) & 1) != 0;
                    var donePending = (Read(Complete) & 1) != 0;
                    Expect(halfPending == (received == 2) && donePending == (received == 4 && channel == 1),
                        "half and full completion flags appear after their respective loops");
                    Expect(DMACompletionIRQ == (halfPending || donePending),
                        "completion flags already drive the IRQ during the next granted transfer");
                    if(halfPending)
                    {
                        Write(halfComplete, 1);
                        Expect(DMACompletionIRQ == donePending, "acknowledging the half flag updates the IRQ during a bus transfer");
                    }
                    received++;
                }), new BusRangeRegistration(traceAddress, 4));

                Write(DMAClockGate, 1);
                for(var word = 0u; word < 5; word++)
                {
                    Write(source + 4 * word, word + 1);
                }
                RunSelfLink(0, 3, new uint[] { 1, 2, 5, 3, 4 });
                RunSelfLink(continuousLink, 3, new uint[] { 1, 2, 3, 4, 5 });
                RunSelfLink(0, 1, new uint[] { 1, 2, 3, 4 });
                CheckGuestSoftwareStart();

                void RunSelfLink(uint mode, uint requests, uint[] order)
                {
                    const uint selfLinkCount = (1u << 15) | 2;
                    expected = order;
                    received = 0;
                    Write(Control, Pause | mode);
                    Write(Done, 3);
                    Write(Complete, 3);
                    Write(halfComplete, 3);
                    WriteDescriptor(Descriptor, source, traceAddress, wordTransfers, selfLinkCount, 0, doneInterrupt | halfInterrupt);
                    Write(Descriptor + 8, 8);
                    Write(Descriptor + 0x14, selfLinkCount << 16); // Keep the trace address fixed across both minor transfers.
                    WriteDescriptor(secondChannel, source + 16, traceAddress, wordTransfers, 1, 0, doneInterrupt);
                    Write(secondChannel + 0x14, 0x00010000);
                    Write(softwareStart, requests);
                    Expect(Read(softwareStart) == requests && (Read(Descriptor + 0x1c) & 7) == 1 &&
                        (Read(Control) & 0x8f000000) == 0, "both START views show queued starts before the channel becomes active");
                    Write(Control, mode);
                    Expect(received == order.Length && Read(Done) == requests && Read(Complete) == requests,
                        "self-link completes its finite descriptor without retriggering it");
                    Expect(Read(softwareStart) == 0 && (Read(Descriptor + 0x1c) & 7) == 2 &&
                        (Read(Control) & 0x8f000000) == 0, "ACTIVE and both START views clear after the transfer");
                }
            }

            public void CheckCyclicLinks()
            {
                const ulong systemClock = 0x4007c000, softwareStart = Control + 0x20;
                const uint source = 0x20002100, trace = 0x50000000, wordTransfers = 0x02020000;
                const uint linkOnDone = 1u << 7, channel1Link = 1u << 8, doneInterrupt = 1u << 15;
                const uint firstValue = 0x12345678, secondValue = 0x87654321;
                var received = 0;
                bus.Register(new WriteObserver(value =>
                {
                    Expect(value == (received % 2 == 0 ? firstValue : secondValue), "the linked channels alternate in order");
                    if(++received == 4)
                    {
                        // Bound the run even when an incorrect implementation services the entire cycle synchronously.
                        Write(Control, Pause);
                    }
                }), new BusRangeRegistration(trace, 4));

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                Write(DMAClockGate, 1);
                Write(source, firstValue);
                Write(source + 4, secondValue);
                WriteDescriptor(Descriptor, source, trace, wordTransfers, 1, 0, linkOnDone | channel1Link | doneInterrupt);
                WriteDescriptor(Descriptor + 0x20, source + 4, trace, wordTransfers, 1, 0, linkOnDone | doneInterrupt);
                Write(Descriptor + 0x14, 0x00010000);
                Write(Descriptor + 0x34, 0x00010000);
                Write(softwareStart, 1);
                Expect(received == 2, "a cyclic DMA chain yields before revisiting a completed channel");
                Expect(Read(softwareStart) == 1 && Read(Done) == 3 && Read(Complete) == 3,
                    "both channels retire and the next linked start stays pending");

                RunFor(250);
                Write(DMAClockGate, 0);
                RunFor(5_000);
                Expect(received == 2, "the repeated linked grant waits with the DMA clock gated");
                Write(DMAClockGate, 1);
                RunFor(749);
                Expect(received == 2, "reopening the gate preserves the remainder of the arbitration cycle");
                RunFor(1);
                Expect(received == 4 && Read(softwareStart) == 1 && (Read(Control) & Pause) != 0,
                    "the linked chain resumes and PAUSE holds the next start");
                RunFor(3_000);
                Expect(received == 4, "PAUSE prevents further cycling while virtual time advances");
            }

            public void CheckMinorAndMajorLinks()
            {
                const ulong minorDescriptor = Descriptor + 0x20, majorDescriptor = Descriptor + 0x40;
                const ulong softwareStart = Control + 0x20;
                const uint source = 0x20002100, destination = 0x20002200;
                const uint minorSource = source + 0x10, minorDestination = destination + 0x10;
                const uint majorSource = source + 0x20, majorDestination = destination + 0x20;
                const uint wordTransfers = 0x02020004, minorLink = (1u << 15) | (1u << 9);
                const uint majorLink = (1u << 7) | (2u << 8), doneInterrupt = 1u << 15;
                const uint firstValue = 0x10101010, minorValue = 0x20202020, majorValue = 0x30303030;

                Write(DMAClockGate, 1);
                for(var offset = 0u; offset < 12; offset += 4)
                {
                    Write(source + offset, firstValue + offset);
                    Write(minorSource + offset, minorValue + offset);
                    Write(majorSource + offset, majorValue + offset);
                    Write(destination + offset, Untouched);
                    Write(minorDestination + offset, Untouched);
                    Write(majorDestination + offset, Untouched);
                }
                WriteDescriptor(Descriptor, source, destination, wordTransfers, minorLink | 2, 0, majorLink | doneInterrupt);
                WriteDescriptor(minorDescriptor, minorSource, minorDestination, wordTransfers, 2, 0, doneInterrupt);
                WriteDescriptor(majorDescriptor, majorSource, majorDestination, wordTransfers, 1, 0, doneInterrupt);

                Write(softwareStart, 1);
                Expect(Read(destination) == firstValue && Read(destination + 4) == Untouched,
                    "the first trigger transfers one word from the initiating channel");
                Expect(Read(minorDestination) == minorValue && Read(minorDestination + 4) == Untouched,
                    "the first trigger starts one transfer on the minor-linked channel");
                Expect(Read(majorDestination) == Untouched && Read(Done) == 0 && Read(Complete) == 0,
                    "the first trigger leaves the major-linked channel and completion flags untouched");

                Write(softwareStart, 1);
                Expect(Read(destination + 4) == firstValue + 4 && Read(destination + 8) == Untouched,
                    "the second trigger completes the initiating channel's block");
                Expect(Read(minorDestination + 4) == minorValue + 4 && Read(minorDestination + 8) == Untouched,
                    "the final trigger starts the minor-linked channel once more");
                Expect(Read(majorDestination) == majorValue && Read(majorDestination + 4) == Untouched,
                    "the major-linked channel transfers once at the end of the block");
                Expect(Read(Done) == 7 && Read(Complete) == 7 &&
                    DMACompletionIRQ && dma.Connections[1].IsSet && dma.Connections[2].IsSet,
                    "all three channels signal block completion");
                Write(Complete, 7);
                Expect(Read(Done) == 7 && Read(Complete) == 0 &&
                    !DMACompletionIRQ && !dma.Connections[1].IsSet && !dma.Connections[2].IsSet,
                    "acknowledging completion clears each IRQ and preserves DONE");
            }

            private void CheckGuestSoftwareStart()
            {
                const int channel = 9;
                const uint channelBit = 1u << channel, source = 0x20002100, destination = 0x20002200;
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const uint wordTransfers = 0x02020004, interrupts = (1u << 15) | (1u << 14), doneFlag = 2;
                const ulong cts = Descriptor + channel * 0x20, csr = cts + 0x1c, triggerCounter = cts + 0x16;
                const ulong halfComplete = Control + 8, softwareStart = Control + 0x20;
                var cpu = (CortexM)machine["sysbus.cpu"];

                Write(DMAClockGate, 3);
                Write(DMAClockGate, 1);
                WriteDescriptor(cts, source, destination, wordTransfers, 3, 0, interrupts);
                for(var index = 0u; index < 3; ++index)
                {
                    Write(source + 4 * index, 0x56789a00 + index);
                    Write(destination + 4 * index, Untouched);
                }
                Write(destination + 12, Untouched);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                cpu.AssembleBlock(code, $@"
ldr r0, ={csr}
ldr r1, ={observations}
ldr r2, ={Control}
ldr r3, ={triggerCounter}
movs r4, #3
trigger:
ldrh r5, [r0]
orr r5, r5, #1
strh r5, [r0]
ldrh r5, [r3]
str r5, [r1]
ldr r5, [r2, #8]
str r5, [r1, #4]
ldr r5, [r2, #4]
str r5, [r1, #8]
ldrh r5, [r0]
str r5, [r1, #12]
adds r1, #16
subs r4, #1
bne trigger
b .
");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Expect(Read(observations) == 2 && Read(observations + 4) == 0 && Read(observations + 8) == 0
                    && Read(observations + 12) == interrupts, "the first SDK halfword start grants one minor loop without raising either flag");
                Expect(Read(observations + 16) == 1 && Read(observations + 20) == channelBit && Read(observations + 24) == 0
                    && Read(observations + 28) == interrupts, "the odd trigger count reaches its half interrupt at TCNT equal to one");
                Expect(Read(observations + 32) == 3 && Read(observations + 36) == channelBit && Read(observations + 40) == channelBit
                    && Read(observations + 44) == (interrupts | doneFlag), "the last SDK request reloads the count and sets DONE and the full flag");
                Expect(Read(destination) == 0x56789a00 && Read(destination + 4) == 0x56789a01 && Read(destination + 8) == 0x56789a02
                    && Read(destination + 12) == Untouched && Read(softwareStart) == 0 && Read(RequestEnable) == 0,
                    "software starts copy three words with hardware requests disabled and no pending start left over");
                Expect(dma.Connections[channel].IsSet, "either pending completion flag keeps the channel IRQ asserted");
                bus.WriteByte(halfComplete + 1, (byte)(channelBit >> 8));
                Expect(Read(halfComplete) == 0 && Read(Complete) == channelBit && dma.Connections[channel].IsSet,
                    "acknowledging the half flag in its byte lane preserves the full flag and IRQ");
                bus.WriteByte(Complete + 1, (byte)(channelBit >> 8));
                Expect(Read(Complete) == 0 && Read(Done) == channelBit && !dma.Connections[channel].IsSet,
                    "acknowledging the full flag lowers the IRQ while leaving DONE set");
            }

            public void CheckCancel()
            {
                const uint source = 0x20002100, traceAddress = 0x50000000, wordToBytes = 0x02000004;
                const uint cancel = 1u << 19, cancelWithError = 1u << 18, doneInterrupt = 1u << 15;
                const uint channelBit = 1u << 3;
                const ulong cts = Descriptor + 0x60, softwareStart = Control + 0x20, errors = Control + 0xc;
                const ulong errorEnable = Control + 0x10, errorStatus = Control + 0x14;

                var received = 0;
                var cancelAt = 0;
                var command = 0u;
                bus.Register(new WriteObserver(value =>
                {
                    Expect(value == 0x11u * (uint)(received + 1), "destination receives bytes in order");
                    if(received++ == cancelAt)
                    {
                        Write(Control, command);
                        Expect((Read(Control) & (cancel | cancelWithError)) == command,
                            "the active DMA accepts the cancel command");
                    }
                }), new BusRangeRegistration(traceAddress, 4));

                Write(DMAClockGate, 1);
                Write(source, 0x44332211);
                Write(source + 4, 0x88776655);
                Write(errorEnable, channelBit);
                CheckCancellation(cancel, 0, 4, false);
                CheckCancellation(cancelWithError, 0, 4, true);
                CheckCancellation(cancelWithError, 7, 8, false);
                CheckGuestCancellation();

                void CheckCancellation(uint currentCommand, int requestedOn, int expectedBytes, bool expectError)
                {
                    received = 0;
                    cancelAt = requestedOn;
                    command = currentCommand;
                    Write(Done, channelBit);
                    Write(Complete, channelBit);
                    Write(errors, channelBit);
                    Write(Control, command);
                    Expect((Read(Control) & (cancel | cancelWithError)) == 0, "cancel while idle has no effect");
                    WriteDescriptor(cts, source, traceAddress, wordToBytes, 1, 0, doneInterrupt);
                    Write(cts + 8, 8);
                    Write(cts + 0x14, 0x00010000);
                    Write(softwareStart, channelBit);
                    Expect(received == expectedBytes && Read(cts) == source + (uint)expectedBytes,
                        "cancel waits for all destination writes of the current source word");
                    Expect(Read(Done) == channelBit && Read(Complete) == channelBit,
                        "a cancelled minor transfer retires normally");
                    Expect((Read(Control) & (cancel | cancelWithError)) == 0, "hardware clears the cancel command");
                    Expect(Read(errors) == (expectError ? channelBit : 0) && dma.ErrorIRQ.IsSet == expectError,
                        "ECX in mid-loop reports an error for the active channel");
                    Expect(Read(errorStatus) == (expectError ? 0x80000003u | cancelWithError : 0u),
                        "the DMA records ERS.ECX and the cancelled channel");
                }

                void CheckGuestCancellation()
                {
                    const ulong systemClock = 0x4007c000;
                    const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                    const uint destination = 0x20002200, active = 1u << 31, activeChannel = 3u << 24;
                    const uint statusMask = active | (0xfu << 24) | cancelWithError;
                    const uint eightCycles = 3u << 4;
                    var cpu = (CortexM)machine["sysbus.cpu"];

                    Write(systemClock, 3); // 12 MHz SIRC.
                    Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                    Write(Done, channelBit);
                    Write(Complete, channelBit);
                    Write(errors, channelBit);
                    Write(destination, Untouched);
                    Write(destination + 4, Untouched);
                    WriteDescriptor(cts, source, destination, wordToBytes, 1, 0, doneInterrupt | eightCycles);
                    Write(cts + 8, 8);
                    bus.WriteWord(cts + 0x14, 1);

                    for(var offset = 0u; offset < 16; offset += 4)
                    {
                        Write(observations + offset, Untouched);
                    }
                    Write(vectors, 0x20003000);
                    Write(vectors + 4, code | 1);
                    cpu.AssembleBlock(code, $@"
ldr r0, ={Control}
ldr r1, ={observations}
ldr r2, ={cancelWithError}
movs r3, #{channelBit}
str r3, [r0, #0x20]
ldr r4, [r0]
str r4, [r1]
orr r4, r4, r2
str r4, [r0]
ldr r4, [r0]
str r4, [r1, #4]
poll:
ldr r4, [r0]
tst r4, r2
bne poll
str r4, [r1, #8]
poll_done:
ldr r4, [r0, #0x24]
tst r4, r3
beq poll_done
str r4, [r1, #12]
b .
");
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = 10;
                    cpu.IsHalted = false;
                    try
                    {
                        RunFor(100_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                    }

                    Expect((Read(observations) & statusMask) == (active | activeChannel),
                        "the guest sees its active DMA channel before requesting ECX");
                    Expect((Read(observations + 4) & statusMask) == (active | activeChannel | cancelWithError),
                        "the guest reads its ECX command while the buffered word still has writes pending");
                    Expect((Read(observations + 8) & cancelWithError) == 0,
                        "the SDK polling sequence exits after hardware clears ECX");
                    Expect(Read(observations + 12) == channelBit && (Read(Control) & statusMask) == 0,
                        "the guest eventually sees DONE and the controller returns to idle");
                    Expect(Read(destination) == 0x44332211 && Read(destination + 4) == Untouched &&
                        Read(cts) == source + 4 && Read(cts + 0x10) == destination + 4,
                        "the guest cancellation drains the buffered source word without reading the second word");
                    Expect(Read(Complete) == channelBit && dma.Connections[3].IsSet && Read(errors) == channelBit &&
                        Read(errorStatus) == (0x80000003u | cancelWithError) && dma.ErrorIRQ.IsSet,
                        "ECX after a guest store publishes both normal retirement and the channel error");
                }
            }

            public void CheckResetDuringCancellation()
            {
                const ulong systemClock = 0x4007c000, softwareStart = Control + 0x20;
                const ulong errors = Control + 0xc, errorEnable = Control + 0x10, errorStatus = Control + 0x14;
                const uint source = 0x20002100, destination = 0x20002200, wordTransfers = 0x02020004;
                const uint active = 1u << 31, cancelWithError = 1u << 18, errorValid = 1u << 31;
                const uint doneInterrupt = 1u << 15, fourCycles = 2u << 4;
                var resetOnError = false;

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                Write(DMAClockGate, 1);
                Write(source, 0x11223344);
                Write(source + 4, 0x55667788);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, doneInterrupt | fourCycles);
                Write(Descriptor + 8, 8);
                Write(errorEnable, 1);
                dma.ErrorIRQ.AddStateChangedHook(ResetOnError);
                try
                {
                    Write(softwareStart, 1);
                    RunFor(4_000);
                    Expect(Read(destination) == 0x11223344 && Read(destination + 4) == Untouched &&
                        (Read(Control) & active) != 0, "the transfer waits after committing its first word");
                    Write(Control, cancelWithError);
                    Expect((Read(Control) & cancelWithError) != 0 && !resetOnError,
                        "ECX stays queued until the current bandwidth wait ends");
                    RunFor(4_000);
                    Expect(resetOnError && Read(DMAClockGate) == 3 && !dma.ErrorIRQ.IsSet,
                        "the ECX error callback completes the IPC reset");
                    Expect(Read(Control) == 0x3000 && Read(Descriptor) == 0 && Read(Done) == 0 && Read(Complete) == 0,
                        "cancellation cannot retire or rewrite a descriptor cleared by reset");
                }
                finally
                {
                    dma.ErrorIRQ.RemoveStateChangedHook(ResetOnError);
                }

                Write(DMAClockGate, 1);
                RunFor(16_000);
                Expect(Read(destination) == 0x11223344 && Read(destination + 4) == Untouched,
                    "releasing reset neither rolls back the first word nor repeats the interrupted transfer");
                WriteDescriptor(Descriptor, source + 4, destination + 4, wordTransfers, 1, 0, 0);
                Write(softwareStart, 1);
                Expect(Read(destination + 4) == 0x55667788 && Read(Done) == 1,
                    "a fresh descriptor can run after the cancellation and reset");

                void ResetOnError(bool asserted)
                {
                    if(asserted)
                    {
                        resetOnError = Read(errors) == 1 && Read(errorStatus) == (errorValid | cancelWithError);
                        Write(DMAClockGate, 3);
                    }
                }
            }

            public void CheckInterruptTiming()
            {
                const int copyChannel = 1, channel = copyChannel + 8;
                const uint channelBit = 1u << channel, wordTransfers = 0x02020004, source = 0x20002100;
                const uint halfInterrupt = 1u << 14, doneInterrupt = 1u << 15;
                const uint vectors = 0x20001000, entry = vectors + 0x100, sourceAddressError = 0x80008000u | channel;
                const ulong errors = Control + 0xc, errorEnable = Control + 0x10, errorStatus = Control + 0x14;
                const ulong softwareStart = Control + 0x20, mirror = 0x800;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var completion = (GPIO)dma.Connections[copyChannel];
                Write(DMAClockGate, 1);
                Write(source, 0x12345678);
                Write(source + 4, 0x90abcdef);
                WriteDescriptor(Descriptor + copyChannel * 0x20, source, Destination, wordTransfers, 2, 0, halfInterrupt | doneInterrupt);
                WriteDescriptor(Descriptor + channel * 0x20, source + 2, Destination, wordTransfers, 1, 0, 0);
                Write(softwareStart, channelBit);
                Expect(Read(errors) == channelBit && Read(errorStatus) == sourceAddressError &&
                    Read(errorEnable) == 0 && !dma.ErrorIRQ.IsSet, "the unaligned source latches a masked channel 9 error");

                Write(vectors, 0x20003000);
                Write(vectors + 4, entry | 1);
                // The same byte selects channel 9 in the high lane and channel 1 in the low lane.
                // Interleave error masking with the two triggers and their separate acknowledgements.
                cpu.AssembleBlock(entry, $@"
movw r0, #0x{Control & 0xffff:x}
movt r0, #0x{Control >> 16:x}
movs r1, #{channelBit >> 8}
movs r2, #0
strb r1, [r0, #0x811]
lsls r3, r1, #8
str r1, [r0, #0x820]
nop
strh r2, [r0, #0x10]
nop
strb r1, [r0, #8]
nop
str r3, [r0, #0x810]
nop
strh r1, [r0, #0x20]
nop
strb r1, [r0, #0xd]
nop
str r1, [r0, #0x804]
wfi
b .");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                var edges = new List<(bool Level, ulong Time, uint Flags)>();
                var copyEdges = new List<(bool Level, ulong Time)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                void RecordEdge(bool level) => edges.Add((level, machine.ClockSource.CurrentValue.Ticks - start, Read(errors)));
                void RecordCopy(bool level) => copyEdges.Add((level, machine.ClockSource.CurrentValue.Ticks - start));
                dma.ErrorIRQ.AddStateChangedHook(RecordEdge);
                completion.AddStateChangedHook(RecordCopy);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(5_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    dma.ErrorIRQ.RemoveStateChangedHook(RecordEdge);
                    completion.RemoveStateChangedHook(RecordCopy);
                }
                Expect(edges.Count == 4, $"expected four IRQ16 edges, observed {edges.Count}");
                Expect(copyEdges.Count == 4, $"expected four IRQ1 edges, observed {copyEdges.Count}");
                for(var i = 0; i < edges.Count; ++i)
                {
                    var expected = (ulong)(i + 1) * 400;
                    Expect(edges[i] == (i % 2 == 0, expected, i == 3 ? 0u : channelBit),
                        $"IRQ16 edge {i + 1} after {expected} ns with CHEIF latched until W1C, observed {edges[i]}");
                    Expect(copyEdges[i] == (i % 2 == 0, expected + 200),
                        $"IRQ1 edge {i + 1} after {expected + 200} ns, observed {copyEdges[i]}");
                }
                Expect(Read(Destination) == Read(source) && Read(Destination + 4) == Read(source + 4)
                    && Read(Done) == 1u << copyChannel, "both channel 1 transfers complete despite the channel 9 error");
                Expect(Read(errorEnable) == channelBit && Read(errors + mirror) == 0 && Read(errorStatus) == 0 &&
                    !dma.ErrorIRQ.IsSet, "acknowledging CHEIF invalidates ERS and releases IRQ16 with CHEIE still enabled");
            }

            public void CheckDescriptorErrors()
            {
                const uint source = 0x20002100, destination = 0x20002200;
                const uint wordTransfers = 0x02020004, halfWordTransfers = 0x01010002, doneInterrupt = 1u << 15;
                const uint channel = 4, channelBit = 1u << (int)channel, otherChannelBit = channelBit << 1;
                const uint linkedCount = (1u << 15) | (channel << 9) | 1;
                const uint sae = 1u << 15, soe = 1u << 14, dae = 1u << 13, doe = 1u << 12, btce = 1u << 11;
                const uint haltOnError = 1u << 16, errorValid = 1u << 31;
                const uint disableRequestOnDone = 1u << 3;
                const byte request = 54;
                const ulong cts = Descriptor + channel * 0x20, otherCts = cts + 0x20;
                const ulong softwareStart = Control + 0x20, errors = Control + 0xc;
                const ulong errorEnable = Control + 0x10, errorStatus = Control + 0x14;
                const ulong systemClock = 0x4007c000;

                Write(DMAClockGate, 1);
                Write(errorEnable, channelBit);
                Write(source, 0xaabbccdd);
                Write(source + 4, 0x12345678);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                CheckError(sae, source + 2, destination, wordTransfers);
                CheckError(soe, source, destination, wordTransfers + 2);
                CheckError(dae, source, destination + 2, wordTransfers);
                CheckError(doe, source, destination, wordTransfers, destinationStep: 2);
                CheckError(btce, source, destination, wordTransfers, bytes: 6);
                CheckError(btce, source, destination, 0x03020008);
                CheckError(sae, source + 4, destination, 0x04050010, destinationStep: 32, bytes: 32);
                CheckError(dae, source, destination + 16, 0x04050010, destinationStep: 32, bytes: 32);
                CheckError(soe | doe, source, destination, 0x04050004, destinationStep: 16, bytes: 32);
                CheckError(btce, source, destination, 0x04050010, destinationStep: 32, bytes: 16);
                CheckError(btce, source, destination, wordTransfers, count: 0);
                CheckError(btce, source, destination, wordTransfers, count: linkedCount, reloadCount: 1);
                CheckError(btce, source, destination, wordTransfers, reloadCount: linkedCount);
                CheckError(sae | doe, source + 1, destination, halfWordTransfers, destinationStep: 1);

                WriteDescriptor(cts, source + 2, destination, wordTransfers, 1, 0, doneInterrupt);
                WriteDescriptor(otherCts, source, destination + 2, wordTransfers, 1, 0, doneInterrupt);
                Write(softwareStart, channelBit);
                Write(errorStatus, uint.MaxValue);
                Expect(Read(errorStatus) == (errorValid | sae | channel) && dma.ErrorIRQ.IsSet,
                    "ERS is read-only while the first channel error is pending");
                Write(softwareStart, otherChannelBit);
                Expect(Read(errors) == (channelBit | otherChannelBit) && Read(errorStatus) == (errorValid | dae | (channel + 1)),
                    "ERS reports the last captured error while CHEIF records both channels");
                Write(errors, channelBit);
                Expect(Read(errors) == otherChannelBit && Read(errorStatus) == (errorValid | dae | (channel + 1)) && !dma.ErrorIRQ.IsSet,
                    "clearing the enabled channel leaves ERS valid for the masked error");
                Write(errors, otherChannelBit);
                Expect(Read(errorStatus) == 0 && !dma.ErrorIRQ.IsSet, "clearing the last channel invalidates the error status");

                WriteDescriptor(cts, source + 4, destination + 4, 0x0202fffc, 1, 0, doneInterrupt);
                Write(cts + 8, 8);
                Write(cts + 0x14, 0x1fffc); // Signed destination offset -4.
                Write(softwareStart, channelBit);
                Expect(Read(destination + 4) == 0x12345678 && Read(destination) == 0xaabbccdd && Read(Done) == channelBit,
                    "aligned negative offsets support reverse-order transfers");
                Write(Done, channelBit);
                Write(Complete, channelBit);

                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                Write(Control, Pause | haltOnError);
                WriteDescriptor(cts, source + 2, destination, wordTransfers, 1, 0, doneInterrupt);
                WriteDescriptor(otherCts, source + 4, destination + 4, wordTransfers, 1, 0, doneInterrupt);
                Write(softwareStart, channelBit | otherChannelBit);
                Write(Control, haltOnError);
                Expect((Read(Control) & Pause) != 0 && Read(destination) == Untouched && Read(destination + 4) == Untouched,
                    "an error with POE latches PAUSE before the next channel");
                Expect(Read(errors) == channelBit && Read(errorStatus) == (errorValid | sae | channel),
                    "the failing channel and configuration error are recorded");
                Write(errors, channelBit);
                Expect(!dma.ErrorIRQ.IsSet && (Read(Control) & Pause) != 0 && Read(destination + 4) == Untouched,
                    "clearing CHEIF lowers the IRQ while PAUSE still holds the queued channel");
                Write(Control, haltOnError);
                Expect(Read(destination + 4) == 0x12345678 && Read(Done) == otherChannelBit && Read(Complete) == otherChannelBit,
                    "the queued valid channel runs after clearing PAUSE");

                Write(Control, 0);
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core and 250 kHz fast bus.
                bus.WriteByte(Selector + channel, request);
                PrepareFaultingRequest();
                dma.PulseRequest(request);
                Expect(Read(RequestStatus) == 0 && Read(RequestEnable) == channelBit && Read(Done) == 0 &&
                    Read(errorStatus) == (errorValid | sae | channel),
                    "a fault consumes the granted pulse without disabling the channel or completing its descriptor");
                Write(cts, source);
                Expect(Read(destination) == Untouched, "fixing the descriptor does not replay the consumed pulse");
                Write(Control, Pause);
                dma.PulseRequest(request);
                Expect(Read(RequestStatus) == channelBit && Read(destination) == Untouched,
                    "an uncleared CHEIF allows a new pulse to queue while PAUSE holds arbitration");
                Write(Control, 0);
                ExpectSuccessfulRetry();

                PrepareFaultingRequest();
                dma.SetRequest(request, true);
                Expect(Read(RequestStatus) == channelBit && Read(RequestEnable) == channelBit &&
                    Read(errorStatus) == (errorValid | sae | channel), "the enabled level remains asserted after the error");
                RunFor(1000);
                Expect(Read(destination) == Untouched && Read(Done) == 0 && dma.ErrorIRQ.IsSet,
                    "a held request can retry a still-invalid descriptor without blocking virtual time");
                Write(cts, source);
                RunFor(999);
                Expect(Read(destination) == Untouched, "the repaired descriptor waits for the next arbitration cycle");
                RunFor(1);
                ExpectSuccessfulRetry();
                dma.SetRequest(request, false);

                CheckErrorIrqDuringTransfer();
                CheckDestinationBusError();
                CheckGuestErrorRecovery();

                void CheckErrorIrqDuringTransfer()
                {
                    const uint observedSource = 0x50000000, active = 1u << 31, fourCycles = 2u << 4;
                    var readCount = 0;
                    bus.Register(new WriteObserver(_ => { }, () =>
                    {
                        readCount++;
                        Expect(Read(errors) == channelBit && dma.ErrorIRQ.IsSet,
                            "the next channel sees the preceding channel's error IRQ before its first read");
                        return 0x12345678;
                    }), new BusRangeRegistration(observedSource, 4));

                    Write(Control, Pause);
                    Write(destination + 4, Untouched);
                    WriteDescriptor(cts, source + 2, destination, wordTransfers, 1, 0, doneInterrupt);
                    WriteDescriptor(otherCts, observedSource, destination + 4, wordTransfers, 1, 0, fourCycles);
                    Write(softwareStart, channelBit | otherChannelBit);
                    Write(Control, 0);
                    Expect(readCount == 1 && (Read(Control) & active) != 0 && Read(destination + 4) == Untouched,
                        "the second channel remains active during its bandwidth wait");

                    Write(errorEnable, 0);
                    Expect(!dma.ErrorIRQ.IsSet && Read(errors) == channelBit,
                        "masking the error IRQ takes effect during the bandwidth wait without clearing CHEIF");
                    Write(errorEnable, channelBit);
                    Expect(dma.ErrorIRQ.IsSet, "unmasking the pending error restores the IRQ during the bandwidth wait");
                    Write(errors, channelBit);
                    Expect(!dma.ErrorIRQ.IsSet && (Read(Control) & active) != 0 && Read(destination + 4) == Untouched,
                        "acknowledging the error lowers the IRQ without advancing the active transfer");
                    RunFor(8_000);
                    Expect(Read(destination + 4) == 0x12345678 && (Read(Control) & active) == 0,
                        "the valid channel retires after the programmed bandwidth waits");
                }

                void PrepareFaultingRequest()
                {
                    Write(Done, channelBit | otherChannelBit);
                    Write(Complete, channelBit | otherChannelBit);
                    Write(destination, Untouched);
                    WriteDescriptor(cts, source + 2, destination, wordTransfers, 1, 0, doneInterrupt | disableRequestOnDone);
                    Write(RequestEnable, channelBit);
                }

                void ExpectSuccessfulRetry()
                {
                    Expect(Read(destination) == 0xaabbccdd && Read(Done) == channelBit && Read(Complete) == channelBit &&
                        Read(RequestEnable) == 0, "successful retry completes the descriptor and applies DREQ");
                    Expect(Read(errors) == channelBit && Read(errorStatus) == (errorValid | sae | channel) && dma.ErrorIRQ.IsSet,
                        "successful retry preserves the captured error and IRQ until CHEIF is cleared");
                    Write(errors, channelBit);
                    Expect(Read(errors) == 0 && !dma.ErrorIRQ.IsSet, "CHEIF remains write-one-to-clear after a retry");
                }

                void CheckError(uint expected, uint src, uint dst, uint widths, uint destinationStep = 4, uint bytes = 4,
                    uint count = 1, uint? reloadCount = null)
                {
                    WriteDescriptor(cts, src, dst, widths, count, 0, doneInterrupt);
                    Write(cts + 8, bytes);
                    Write(cts + 0x14, (count << 16) | destinationStep);
                    if(reloadCount.HasValue)
                    {
                        bus.WriteWord(cts + 0x1e, (ushort)reloadCount.Value);
                    }
                    Write(softwareStart, channelBit);
                    Expect(Read(errors) == channelBit && Read(errorStatus) == (errorValid | expected | channel) && dma.ErrorIRQ.IsSet,
                        $"descriptor reports ERS cause 0x{expected:x} on the correct channel");
                    Expect(Read(Done) == 0 && Read(Complete) == 0 && Read(destination) == Untouched &&
                        Read(destination + 4) == Untouched && Read(cts) == src && Read(cts + 0x10) == dst,
                        "a configuration fault leaves the descriptor and destination unchanged");
                    Write(errors, channelBit);
                }
            }

            private void CheckDestinationBusError()
            {
                const int channel = 4, request = 54;
                const uint channelBit = 1u << channel, source = 0x20002300, destination = 0x20002400;
                const uint faultingPeripheral = 0x50000200, burstTransfers = 0x04040010;
                const uint doneInterrupt = 1u << 15, disableRequests = 1u << 3, validDestinationError = 0x80000100u | channel;
                const ulong cts = Descriptor + channel * 0x20, errors = Control + 0xc, errorEnable = Control + 0x10;
                const ulong errorStatus = Control + 0x14;
                var attempts = 0;
                var committed = new uint[4];
                Array.Fill(committed, Untouched);
                for(var index = 0; index < committed.Length; ++index)
                {
                    var word = index;
                    bus.Register(new WriteObserver(value =>
                    {
                        Expect(attempts++ == word, "the burst writes its destination words in ascending order");
                        if(word == 2)
                        {
                            throw new BusAccessException(BusAccessError.GenericError);
                        }
                        committed[word] = value;
                    }), new BusRangeRegistration(faultingPeripheral + 4u * (uint)word, 4));
                    Write(source + 4u * (uint)word, 0x11223300u + (uint)word);
                    Write(destination + 4u * (uint)word, Untouched);
                }

                Write(DMAClockGate, 3);
                Write(DMAClockGate, 1);
                WriteDescriptor(cts, source, faultingPeripheral, burstTransfers, 1, 0, doneInterrupt | disableRequests);
                Write(cts + 8, 16);
                bus.WriteWord(cts + 0x14, 16);
                bus.WriteByte(Selector + channel, request);
                Write(errorEnable, channelBit);
                Write(RequestEnable, channelBit);
                dma.PulseRequest(request);
                Expect(attempts == 3 && committed[0] == 0x11223300 && committed[1] == 0x11223301
                    && committed[2] == Untouched && committed[3] == Untouched,
                    "a destination bus error stops the burst after the writes that already committed");
                Expect(Read(errorStatus) == validDestinationError && Read(errors) == channelBit && dma.ErrorIRQ.IsSet,
                    "the failing write records ERS.DBE for the destination channel");
                Expect(Read(cts) == source + 16 && Read(cts + 0x10) == faultingPeripheral && bus.ReadWord(cts + 0x16) == 1,
                    "the source advances for its completed burst and the incomplete destination burst keeps its address and count");
                Expect(Read(Done) == 0 && Read(Complete) == 0 && !dma.Connections[channel].IsSet
                    && Read(RequestStatus) == 0 && Read(RequestEnable) == channelBit,
                    "the failing pulse is consumed without completing the block or applying DREQ");

                Write(cts, source);
                Write(cts + 0x10, destination);
                dma.PulseRequest(request);
                for(var index = 0u; index < 4; ++index)
                {
                    Expect(Read(destination + 4 * index) == 0x11223300 + index, "a fresh request writes the repaired destination");
                }
                Expect(attempts == 3 && Read(Done) == channelBit && Read(Complete) == channelBit
                    && dma.Connections[channel].IsSet && Read(RequestEnable) == 0 && Read(errorStatus) == validDestinationError,
                    "successful recovery applies DREQ and leaves the original error latched until acknowledgment");
                Write(errors, channelBit);
                Expect(!dma.ErrorIRQ.IsSet && Read(errorStatus) == 0 && dma.Connections[channel].IsSet,
                    "acknowledging DBE lowers the error IRQ independently of completion");
            }

            private void CheckGuestErrorRecovery()
            {
                const int channel = 4, request = 54;
                const uint channelBit = 1u << channel, source = 0x20002100, destination = 0x20002200;
                const uint vectors = 0x20000000, code = 0x20000100, handler = 0x20000300, observations = 0x20000500;
                const uint irq = 16, exception = 16 + irq, expectedError = 0x80008000u | channel;
                const uint wordTransfers = 0x02020004, doneInterrupt = 1u << 15, disableRequests = 1u << 3;
                const ulong cts = Descriptor + channel * 0x20, errors = Control + 0xc, errorEnable = Control + 0x10;
                const ulong errorStatus = Control + 0x14;
                const ulong nvicEnable = 0xe000e100, nvicPending = 0xe000e200, nvicClearPending = 0xe000e280;
                var cpu = (CortexM)machine["sysbus.cpu"];

                Write(DMAClockGate, 3);
                Write(DMAClockGate, 1);
                Write(source, 0x89abcdef);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                for(var offset = 0u; offset < 36; offset += 4)
                {
                    Write(observations + offset, 0);
                }
                WriteDescriptor(cts, source + 2, destination, wordTransfers, 1, 0, doneInterrupt | disableRequests);
                bus.WriteByte(Selector + channel, request);
                Write(errorEnable, channelBit);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                Write(vectors + exception * 4, handler | 1);

                cpu.AssembleBlock(code, $@"
ldr r0, ={Control}
ldr r1, ={observations}
movs r2, #{channelBit}
str r2, [r1, #32]
str r2, [r0, #0x18]
wait_for_handler:
ldr r3, [r1, #16]
cmp r3, #0
beq wait_for_handler
ldr r3, [r0, #0x18]
str r3, [r1, #20]
ldr r3, ={cts}
ldr r4, ={source}
str r4, [r3]
str r2, [r0, #0x18]
wait_for_done:
ldr r3, [r0, #0x24]
tst r3, r2
beq wait_for_done
str r3, [r1, #24]
ldr r3, [r0, #4]
str r3, [r1, #28]
b .
");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={Control}
ldr r1, ={observations}
movs r2, #{channelBit}
mrs r3, ipsr
str r3, [r1]
ldr r3, [r0, #0x14]
str r3, [r1, #4]
ldr r3, [r0, #0xc]
str r3, [r1, #8]
ldr r3, ={destination}
ldr r3, [r3]
str r3, [r1, #12]
ldr r3, [r0, #0x18]
bic r3, r3, r2
str r3, [r0, #0x18]
str r2, [r0, #0x24]
str r2, [r0, #4]
str r2, [r0, #0xc]
ldr r3, [r1, #16]
adds r3, r3, #1
str r3, [r1, #16]
bx lr
");

                Write(nvicClearPending, 1u << (int)irq);
                Write(nvicEnable, 1u << (int)irq);
                dma.SetRequest(request, true);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                var guestException = Read(observations);
                var guestErrorStatus = Read(observations + 4);
                var guestErrorFlags = Read(observations + 8);
                var guestDestination = Read(observations + 12);
                if(guestException != exception || guestErrorStatus != expectedError
                    || guestErrorFlags != channelBit || guestDestination != Untouched)
                {
                    throw new RecoverableException($"DMA error IRQ entry at PC {cpu.PC} captured IPSR=0x{guestException:x}, " +
                        $"ERS=0x{guestErrorStatus:x}, CHEIF=0x{guestErrorFlags:x}, and destination=0x{guestDestination:x}. " +
                        $"Thread marker=0x{Read(observations + 32):x}, handler count={Read(observations + 16)}, " +
                        $"DMA REQEN=0x{Read(RequestEnable):x}, REQS=0x{Read(RequestStatus):x}, ERS=0x{Read(errorStatus):x}, " +
                        $"CHEIF=0x{Read(errors):x}, IRQ={dma.ErrorIRQ.IsSet}, NVIC ISER=0x{Read(nvicEnable):x}, " +
                        $"ISPR=0x{Read(nvicPending):x}, and VTOR=0x{cpu.VectorTableOffset:x}.");
                }
                Expect(Read(observations + 16) == 1 && Read(observations + 20) == 0
                    && Read(errors) == 0 && !dma.ErrorIRQ.IsSet && (Read(nvicPending) & (1u << (int)irq)) == 0,
                    "the SDK handler disables the failing channel, acknowledges the error and returns once");
                Expect(Read(observations + 24) == channelBit && Read(observations + 28) == channelBit
                    && Read(destination) == 0x89abcdef && Read(destination + 4) == Untouched
                    && Read(RequestEnable) == 0 && Read(RequestStatus) == channelBit && dma.Connections[channel].IsSet,
                    "the repaired channel completes once from the same held request and applies DREQ");
                dma.SetRequest(request, false);
            }

            public void CheckSimultaneousSPIRequests()
            {
                const ulong systemClock = 0x4007c000, spiClock = 0x4007d000 + 46 * 4;
                const uint spiBase = 0x4002e000, spiData = spiBase + 0x24, receiveFifo = spiBase + 0x20;
                const uint source = 0x20002100, destination = 0x20002200;
                const uint nextSource = source + 0x10, nextDestination = destination + 0x10;
                const uint transmit = 1, receive = 2, channels = transmit | receive;
                const uint txRequest = 0x43, rxRequest = 0x42, spiEnableWithDMA = 0x30000001;
                const uint mode3EightBits = 0xc0000007, fifoCountMask = 7u << 8;
                const uint wordTransfers = 0x02020000, fourCycles = 2u << 4;
                const uint active = 1u << 31, activeChannelMask = 0xfu << 24;
                const uint doneInterrupt = 1u << 15, disableRequests = 1u << 3;
                const ulong receiveCts = Descriptor + 0x20;
                var spi = (YuntuSPI)machine["sysbus.spi4"];

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                Write(DMAClockGate, 1);
                Write(spiClock, 0x201);
                Write(spiBase + 4, mode3EightBits);
                Write(spiBase, spiEnableWithDMA);
                Write(spiData, 0x65);
                Write(source, 0xb2);
                Write(nextSource, 0x5e);
                Write(nextSource + 4, 0x74);
                Write(destination, Untouched);
                Write(nextDestination, Untouched);
                Write(nextDestination + 4, Untouched);
                Write(nextDestination + 8, Untouched);
                WriteDescriptor(Descriptor, source, spiData, wordTransfers | 4, 1, 0, fourCycles | doneInterrupt | disableRequests);
                bus.WriteWord(Descriptor + 0x14, 0); // Hold the TX peripheral address fixed.
                WriteDescriptor(receiveCts, spiData, destination, wordTransfers, 1, 0, fourCycles | doneInterrupt | disableRequests);
                Write(Selector, txRequest | (rxRequest << 8));
                Write(RequestEnable, channels);
                Expect((Read(RequestStatus) & channels) == 0 && (Read(Control) & active) == 0,
                    "the nonempty TX FIFO and empty RX FIFO leave both DMA channels idle");

                Expect(spi.Transmit(0x94) == 0x65, "one SPI byte empties TX and fills RX");
                Expect((Read(Control) & (active | activeChannelMask)) == active,
                    "simultaneous SPI requests grant lower-numbered TX before RX");
                Expect((Read(RequestStatus) & channels) == channels && (Read(receiveFifo) & fifoCountMask) == (1u << 8),
                    "the TX read leaves the RX request asserted and its byte in the FIFO");
                RunFor(8_000);
                Expect(Read(Complete) == transmit && (Read(Control) & (active | activeChannelMask)) == (active | (1u << 24))
                    && Read(destination) == Untouched, "RX gets the next grant after TX retires");
                Expect(DMACompletionIRQ && Read(Done) == transmit && Read(RequestEnable) == receive,
                    "TX reaches its interrupt handler while RX still owns the bus");
                RearmFromInterrupt(transmit, Descriptor, Descriptor, nextSource);
                Expect(!DMACompletionIRQ && Read(RequestEnable) == channels && Read(Descriptor + 0x10) == spiData,
                    "the TX handler acknowledges completion and rearms TX without changing its peripheral address");
                RunFor(8_000);
                Expect(Read(Complete) == receive && Read(Done) == receive && Read(destination) == 0x94
                    && Read(RequestEnable) == transmit && dma.Connections[1].IsSet, "RX completes while TX waits for a new request");
                RearmFromInterrupt(receive, receiveCts, receiveCts + 0x10, nextDestination);
                Expect(Read(Complete) == 0 && Read(Done) == 0 && Read(RequestEnable) == channels
                    && Read(receiveCts) == spiData && !dma.Connections[1].IsSet,
                    "the RX handler rearms RX without changing its peripheral address");

                Expect(spi.Transmit(0xff) == 0xb2, "the previous TX byte is still queued after both handlers");
                RunFor(16_000);
                Expect(Read(nextDestination) == 0xff && Read(nextDestination + 4) == Untouched
                    && Read(Complete) == 0 && Read(Done) == 0 && Read(RequestEnable) == channels,
                    "one frame advances each rearmed channel by a single minor loop");
                Expect(spi.Transmit(0x27) == 0x5e, "the first rearmed TX byte uses the new source address");
                RunFor(16_000);
                Expect(Read(nextDestination + 4) == 0x27 && Read(Complete) == channels && Read(Done) == channels
                    && Read(RequestEnable) == 0 && DMACompletionIRQ && dma.Connections[1].IsSet,
                    "the second frame completes both rearmed blocks and disables their requests again");
                Expect(spi.Transmit(0x43) == 0x74, "the second rearmed TX byte comes from the next source word");
                RunFor(16_000);
                Expect(Read(nextDestination + 8) == Untouched && Read(RequestEnable) == 0,
                    "the next SPI request cannot write beyond the completed RX block");
                spi.FinishTransmission();
                CheckSPIReloadWhileDMAGated();
                CheckSPIResetBeforeMajorLink();

                void RearmFromInterrupt(uint channel, ulong cts, ulong memoryAddressRegister, uint memoryAddress)
                {
                    Write(Done, channel);
                    Write(Complete, channel);
                    Write(memoryAddressRegister, memoryAddress);
                    bus.WriteWord(cts + 0x1e, 2); // TCNTRV, then TCNT as DMA_CTSSetTriggerCount does.
                    bus.WriteWord(cts + 0x16, 2);
                    Write(RequestEnable, Read(RequestEnable) | channel);
                }
            }

            private void CheckSPIResetBeforeMajorLink()
            {
                const ulong spiClock = 0x4007d000 + 46 * 4, softwareStart = Control + 0x20;
                const uint spiBase = 0x4002e000, spiData = spiBase + 0x24, rxRequest = 0x42;
                const uint mode3EightBits = 0xc0000007, spiEnableWithRxDMA = (1u << 28) | 1;
                const uint received = 0x20002200, source = 0x20002100, destination = 0x20002210;
                const uint firstWord = 0x13579bdf, linkedWord = 0x2468ace0;
                const uint wordTransfers = 0x02020004, disableRequests = 1u << 3;
                const uint doneInterrupt = 1u << 15, majorLinkToChannelZero = 1u << 7;
                var spi = (YuntuSPI)machine["sysbus.spi4"];
                var completion = (GPIO)dma.Connections[0];
                var rearmed = false;

                Write(source, firstWord);
                Write(source + 4, linkedWord);
                ResetDMA();
                StartLinkedChain();
                Expect(Read(destination) == firstWord && Read(destination + 4) == linkedWord,
                    "a fresh major link runs both descriptors without a wait");

                ResetDMA();
                Write(spiClock, 0x203);
                Write(spiClock, 0x201);
                Write(spiBase + 4, mode3EightBits);
                Write(spiBase, spiEnableWithRxDMA);
                Write(received, Untouched);
                WriteDescriptor(Descriptor, spiData, received, 0x02020000, 1, 0, doneInterrupt | disableRequests);
                Write(Selector, rxRequest);
                Write(RequestEnable, 1);

                completion.AddStateChangedHook(RearmOnReceiveCompletion);
                try
                {
                    spi.Transmit(0x94);
                    Expect(rearmed && Read(received) == 0x94, "the SPI4 RX word is committed before the DMA reset");
                    Expect(Read(destination) == firstWord, "the replacement descriptor runs after reset");
                    Expect(Read(destination + 4) == linkedWord,
                        "a descriptor linked after reset does not wait on the pre-reset completion");
                    Expect(Read(Done) == 3 && Read(Complete) == 0 && !completion.IsSet,
                        "only the fresh descriptors remain done and the old IRQ is cleared");
                }
                finally
                {
                    completion.RemoveStateChangedHook(RearmOnReceiveCompletion);
                    spi.FinishTransmission();
                }

                void ResetDMA()
                {
                    Write(DMAClockGate, 3);
                    Write(DMAClockGate, 1);
                }

                void StartLinkedChain()
                {
                    Write(destination, Untouched);
                    Write(destination + 4, Untouched);
                    WriteDescriptor(Descriptor, source + 4, destination + 4, wordTransfers, 1, 0, 0);
                    WriteDescriptor(Descriptor + 0x20, source, destination, wordTransfers, 1, 0, majorLinkToChannelZero);
                    Write(softwareStart, 2);
                }

                void RearmOnReceiveCompletion(bool asserted)
                {
                    if(!asserted || rearmed)
                    {
                        return;
                    }
                    rearmed = true;
                    ResetDMA();
                    StartLinkedChain();
                }
            }

            private void CheckSPIReloadWhileDMAGated()
            {
                const ulong spiClock = 0x4007d000 + 46 * 4, cts = Descriptor + 0x20;
                const uint spiBase = 0x4002e000, spiData = spiBase + 0x24, receiveFifo = spiBase + 0x20;
                const uint destination = 0x20002200, nextDestination = destination + 0x10, reloadAddress = 0x50000100;
                const uint receive = 1u << 1, rxRequest = 0x42, wordTransfers = 0x02020000;
                const uint doneInterrupt = 1u << 15, reload = 1u << 6, disableRequests = 1u << 3;
                const uint active = 1u << 31, activeMask = active | (0xfu << 24), fifoCountMask = 7u << 8;
                var spi = (YuntuSPI)machine["sysbus.spi4"];
                var nextDescriptor = new uint[]
                {
                    spiData, wordTransfers, 4, 0, nextDestination, 0x10004, 0,
                    (1u << 16) | doneInterrupt | disableRequests,
                };
                var wordsRead = 0;
                for(var index = 0; index < nextDescriptor.Length; ++index)
                {
                    var word = index;
                    bus.Register(new WriteObserver(_ => { }, () =>
                    {
                        Expect(word == wordsRead, "SPI RX's DMA reload reads each descriptor word once in address order");
                        Expect(Read(cts + 0x10) == destination + 4 && Read(cts + 0x18) == reloadAddress && Read(Complete) == 0,
                            "SPI RX's predecessor descriptor remains visible through the final fetch access");
                        if(++wordsRead == 3)
                        {
                            Write(DMAClockGate, 0);
                        }
                        return nextDescriptor[word];
                    }), new BusRangeRegistration(reloadAddress + 4u * (uint)word, 4));
                }

                Write(DMAClockGate, 3);
                Write(spiClock, 0x203);
                Write(DMAClockGate, 1);
                Write(spiClock, 0x201);
                Write(spiBase + 4, 0xc0000007); // Mode 3, eight-bit words.
                Write(spiBase, 0x10000001); // Enable SPI and receive DMA.
                Write(spiData, 0xa5);
                Write(spiData, 0xc3);
                Write(destination, Untouched);
                Write(nextDestination, Untouched);
                WriteDescriptor(cts, spiData, destination, wordTransfers, 1, reloadAddress, reload | doneInterrupt);
                Write(Selector, rxRequest << 8);
                Write(RequestEnable, receive);

                Expect(spi.Transmit(0x39) == 0xa5 && Read(destination) == 0x39 && wordsRead == 3,
                    "the first SPI frame commits before its DMA descriptor fetch suspends");
                Expect((Read(Control) & activeMask) == (active | (1u << 24)) && Read(Complete) == 0 && !dma.Connections[1].IsSet,
                    "the SPI RX channel keeps its DMA grant without reporting completion while gated");
                Expect(spi.Transmit(0x72) == 0xc3, "SPI shifts another word on the same selection with the DMA clock gated");
                RunFor(20_000);
                Expect(wordsRead == 3 && Read(nextDestination) == Untouched && Read(RequestStatus) == receive
                    && (Read(receiveFifo) & fifoCountMask) == (1u << 8),
                    "the second SPI word and its request remain pending without advancing the descriptor fetch");

                Write(DMAClockGate, 1);
                Expect(wordsRead == nextDescriptor.Length && Read(cts + 0x10) == nextDestination
                    && Read(cts + 0x18) == 0 && Read(Complete) == receive && dma.Connections[1].IsSet
                    && Read(Done) == 0 && Read(RequestStatus) == receive,
                    "the resumed fetch publishes the new CTS and predecessor completion with the SPI word still pending");
                Write(Complete, receive);
                RunFor(7_999);
                Expect(Read(nextDestination) == Untouched && !dma.Connections[1].IsSet,
                    "SPI RX waits for the reloaded descriptor's arbitration deadline");
                RunFor(1);
                Expect(Read(destination) == 0x39 && Read(nextDestination) == 0x72 && Read(Complete) == receive
                    && dma.Connections[1].IsSet && Read(Done) == receive && Read(RequestEnable) == 0
                    && Read(RequestStatus) == 0 && (Read(receiveFifo) & fifoCountMask) == 0,
                    "the new CTS transfers the second SPI word once and disables its request at completion");
                spi.FinishTransmission();
            }

            public void CheckBandwidth()
            {
                const uint source = 0x50000000, destination = source + 0x10, wordTransfers = 0x02020000;
                const uint doneInterrupt = 1u << 15, fourCycles = 2u << 4, eightCycles = 3u << 4;
                const uint active = 1u << 31, cancel = 1u << 19;
                const uint channelStart = 1, channelDone = 2, channelActive = 4;
                const ulong softwareStart = Control + 0x20, otherCts = Descriptor + 0x20;
                const ulong csr = Descriptor + 0x1c, otherCsr = otherCts + 0x1c;
                const ulong sourceAddress = Descriptor, destinationAddress = Descriptor + 0x10;
                const ulong systemClock = 0x4007c000;
                const uint coreAtOneMHz = 0x000b0300, coreAtTwoMHz = 0x00050300;

                var readCount = 0;
                var writeCount = 0;
                var destinationWord = Untouched;
                bus.Register(new WriteObserver(_ => { }, () => 0xcafe0000u + (uint)++readCount),
                    new BusRangeRegistration(source, 8));
                bus.Register(new WriteObserver(value =>
                {
                    writeCount++;
                    destinationWord = value;
                    Expect(value == 0xcafe0000u + (uint)writeCount, "DMA delivers the word captured by the matching read");
                }), new BusRangeRegistration(destination, 8));
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, coreAtOneMHz);
                Write(DMAClockGate, 1);

                StartTransfer(fourCycles, 8);
                Expect(readCount == 1 && writeCount == 0 && (Read(Control) & active) != 0,
                    "the first read runs at the grant and the DMA remains active during its wait");
                Expect(Read(sourceAddress) == source + 4 && Read(destinationAddress) == destination,
                    "only SADDR advances after the first read and before the first write");
                Expect((Read(csr) & 7) == (channelStart | channelActive) && Read(softwareStart) == 0,
                    "the active CTS shows START and ACTIVE after arbitration consumes the software request");
                Write(Control, Pause);
                WriteDescriptor(otherCts, source, destination, wordTransfers, 1, 0, doneInterrupt);
                Write(softwareStart, 2);
                Expect((Read(otherCsr) & 7) == channelStart,
                    "a different channel queued during PAUSE shows START without ACTIVE");
                RunFor(3999);
                Expect(writeCount == 0, "the first write waits four full core cycles");
                RunFor(1);
                Expect(readCount == 1 && writeCount == 1, "the first write occurs at the deadline");
                Expect(Read(sourceAddress) == source + 4 && Read(destinationAddress) == destination + 4,
                    "DADDR advances as soon as the first write completes");
                RunFor(3999);
                Expect(readCount == 1, "the second read waits after the first write");
                RunFor(1);
                Expect(readCount == 2 && writeCount == 1, "the second read occurs eight cycles from the grant");
                Expect(Read(sourceAddress) == source + 8 && Read(destinationAddress) == destination + 4,
                    "the two CTS cursors independently identify the next bus groups");
                RunFor(4000);
                Expect(writeCount == 2 && Read(Done) == 0 && !DMACompletionIRQ, "the second write precedes retirement");
                Expect(Read(sourceAddress) == source + 8 && Read(destinationAddress) == destination + 8,
                    "DADDR advances after the last write while the DMA still has to retire the transfer");
                RunFor(4000);
                Expect(Read(Done) == 1 && DMACompletionIRQ && readCount == 2 && (Read(Control) & active) == 0,
                    "PAUSE allows the active transfer to retire and holds the queued grant");
                Expect((Read(csr) & 7) == channelDone && (Read(otherCsr) & 7) == channelStart,
                    "retirement clears START only on the channel that finished");
                Write(Control, 0);
                Expect(Read(Done) == 3 && readCount == 3 && writeCount == 3, "clearing PAUSE serves the queued unstalled channel");

                StartTransfer(eightCycles, 4);
                RunFor(2250);
                Write(DMAClockGate, 0);
                RunFor(20_000);
                Write(DMAClockGate, 1);
                RunFor(5749);
                Expect(writeCount == 0 && (Read(Control) & active) != 0, "the gate preserves the fractional part of the wait");
                RunFor(1);
                Expect(writeCount == 1 && Read(Done) == 0, "the write resumes after eight active cycles");
                RunFor(8000);
                Expect(Read(Done) == 1 && DMACompletionIRQ, "the final wait also uses eight cycles");

                foreach(var gateClock in new[] { false, true })
                {
                    var change = gateClock ? "gated core rate change" : "active core rate change";
                    StartTransfer(eightCycles, 4);
                    RunFor(2_250);
                    if(gateClock)
                    {
                        Write(DMAClockGate, 0);
                    }
                    Write(systemClock + 4, coreAtTwoMHz);
                    if(gateClock)
                    {
                        RunFor(20_000);
                        Expect(readCount == 1 && writeCount == 0 && Read(Done) == 0,
                            "a core rate change cannot advance the DMA while gated");
                        Write(DMAClockGate, 1);
                    }

                    // After 2.25 cycles at 1 MHz, the remaining 5.75 cycles at 2 MHz take 2,875 ns.
                    RunFor(2_874);
                    Expect(readCount == 1 && writeCount == 0 && (Read(Control) & active) != 0,
                        $"{change}: the latched word waits until the fractional deadline");
                    RunFor(1);
                    Expect(readCount == 1 && writeCount == 1 && destinationWord == 0xcafe0001 && Read(Done) == 0,
                        $"{change}: the preserved fraction sets the next write deadline");
                    RunFor(3_999);
                    Expect(Read(Done) == 0 && !DMACompletionIRQ, $"{change}: retirement waits eight more cycles at 2 MHz");
                    RunFor(1);
                    Expect(Read(Done) == 1 && Read(Complete) == 1 && DMACompletionIRQ,
                        $"{change}: completion is reported at the final deadline");
                    Write(Complete, 1);
                    RunFor(8_000);
                    Expect(readCount == 1 && writeCount == 1 && Read(Complete) == 0 && !DMACompletionIRQ,
                        $"{change}: neither the write nor completion repeats");
                    Write(systemClock + 4, coreAtOneMHz);
                }

                const uint vectors = 0x20000000, code = 0x20000100;
                var cpu = (CortexM)machine["sysbus.cpu"];
                Write(vectors, 0x20003f00);
                Write(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.AssembleBlock(code, "b .");
                cpu.IsHalted = false;
                try
                {
                    Write(Control, DebugDisable);
                    StartTransfer(eightCycles, 4);
                    RunFor(2_250);
                    cpu.IsHalted = true;
                    Write(systemClock + 4, coreAtTwoMHz);
                    RunFor(20_000);
                    Expect(readCount == 1 && writeCount == 0 && destinationWord == Untouched,
                        "DBGDIS preserves the latched word without writing it while the core is halted");
                    Expect(Read(Done) == 0 && !DMACompletionIRQ && (Read(Control) & active) != 0,
                        "the halted DMA keeps the channel active without reporting completion");

                    cpu.IsHalted = false;
                    RunFor(2_874);
                    Expect(writeCount == 0 && destinationWord == Untouched, "one nanosecond remains in the resumed bandwidth wait");
                    RunFor(1);
                    Expect(readCount == 1 && writeCount == 1 && destinationWord == 0xcafe0001 && Read(Done) == 0,
                        "resuming the core writes the original latched word without reading it again");
                    RunFor(3_999);
                    Expect(Read(Done) == 0 && !DMACompletionIRQ, "retirement waits eight cycles at the resumed core rate");
                    RunFor(1);
                    Expect(writeCount == 1 && Read(Done) == 1 && DMACompletionIRQ,
                        "the resumed DMA retires after its final wait without duplicating the write");
                }
                finally
                {
                    cpu.IsHalted = true;
                    Write(Control, 0);
                    Write(systemClock + 4, coreAtOneMHz);
                }

                StartTransfer(eightCycles, 8);
                RunFor(8000);
                Write(Control, cancel);
                RunFor(8000);
                Expect(Read(Done) == 1 && readCount == 1 && writeCount == 1, "cancel during the gap stops before the next read");

                StartTransfer(eightCycles, 4);
                Write(DMAClockGate, 3);
                Write(DMAClockGate, 1);
                RunFor(20_000);
                Expect(readCount == 1 && writeCount == 0 && Read(Done) == 0, "IPC reset discards the buffered word and its deadline");
                CheckGuestStartBandwidth();

                void StartTransfer(uint bandwidth, uint bytes)
                {
                    readCount = writeCount = 0;
                    destinationWord = Untouched;
                    Write(Done, 3);
                    Write(Complete, 3);
                    WriteDescriptor(Descriptor, source, destination, wordTransfers | 4, 1, 0, doneInterrupt | bandwidth);
                    Write(Descriptor + 8, bytes);
                    Write(softwareStart, 1);
                }
            }

            public void CheckFractionalCoreClock()
            {
                const ulong systemClock = 0x4007c000, softwareStart = Control + 0x20;
                const uint source = 0x20002100, destination = 0x20002200;
                const uint wordTransfers = 0x02020004, fourCycles = 2u << 4, pllActiveAndLocked = 0x21;

                Write(systemClock + 4, 2); // Keep the slow bus within range, with CORE_CLK undivided.
                Write(systemClock + 0x20, 0x00180a11); // FIRC × 25 / 22 = 1.2 GHz / 11.
                Write(systemClock, 1);
                RunFor(620_000);
                Expect((Read(systemClock + 8) & 0x23) == pllActiveAndLocked, "the fractional PLL is locked and drives CORE_CLK directly");
                Write(DMAClockGate, 1);
                Write(source, 0x11223344);
                Write(source + 4, 0x55667788);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles);
                Write(Descriptor + 8, 8);

                Write(softwareStart, 1);
                RunFor(36);
                Expect(Read(destination) == Untouched, "the first write waits for four physical core cycles");
                RunFor(1);
                Expect(Read(destination) == 0x11223344, "the first write commits at 37 ns");
                RunFor(72);
                Expect(Read(destination + 4) == Untouched, "the second write is still pending at 109 ns");
                RunFor(1);
                Expect(Read(destination + 4) == 0x55667788, "the second write commits after twelve physical core cycles at 110 ns");
                RunFor(37);
                Expect(Read(Done) == 1, "the DMA retires after the final bandwidth wait");

                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles);
                Write(Descriptor + 8, 8);
                Write(softwareStart, 1);
                RunFor(22); // 2.4 core cycles have elapsed.
                Write(DMAClockGate, 0);
                Write(systemClock + 4, 0x00010002); // Divide CORE_CLK by two while the DMA is gated.
                RunFor(1000);
                Expect(Read(destination) == Untouched, "neither DMA word commits while the IPC gate is closed");
                Write(DMAClockGate, 1);
                RunFor(29);
                Expect(Read(destination) == Untouched, "the rescaled first write is pending at 29 ns");
                RunFor(1);
                Expect(Read(destination) == 0x11223344, "the 1.6 remaining core cycles round to 30 ns");
                RunFor(145);
                Expect(Read(destination + 4) == Untouched, "the rescaled second write is pending at 175 ns");
                RunFor(1);
                Expect(Read(destination + 4) == 0x55667788, "the second write preserves phase and commits at 176 ns");
                RunFor(74);
                Expect(Read(Done) == 1, "the rescaled final bandwidth wait retires the transfer");
                Write(systemClock + 4, 2);

                const uint alwaysOnRequest = 62;
                const ulong repeatedDestination = destination + 0x20;
                Write(Selector, alwaysOnRequest);
                for(var word = 0u; word < 8; word++)
                {
                    Write(repeatedDestination + word * 4, Untouched);
                }
                WriteDescriptor(Descriptor, source, (uint)repeatedDestination, 0x02020000, 1, 0, 0);
                Write(RequestEnable, 1);
                RunFor(54);
                Expect(Read(repeatedDestination + 20) == 0x11223344 && Read(repeatedDestination + 24) == Untouched,
                    "six completed blocks leave another request pending at 54 ns");
                RunFor(1);
                Expect(Read(repeatedDestination + 24) == 0x11223344 && Read(repeatedDestination + 28) == Untouched,
                    "the seventh block completes after six physical arbitration cycles at 55 ns");
                Write(RequestEnable, 0);

                Write(DMAClockGate, 3); // Start this trace with zero elapsed DMA clock cycles.
                Write(DMAClockGate, 1);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles);
                Write(Descriptor + 8, 8);
                Write(softwareStart, 1);
                RunFor(1);
                Write(systemClock, 0);
                Expect((Read(systemClock + 8) & 0x23) == 0x20, "FIRC drives CORE_CLK while the fractional PLL stays locked");
                RunFor(25);
                Write(systemClock, 1);
                Expect((Read(systemClock + 8) & 0x23) == pllActiveAndLocked, "the DMA wait resumes on the retained fractional PLL");
                // At the PLL rate, 25 ns on FIRC is equivalent to 22 ns on the PLL.
                RunFor(86);
                Expect(Read(destination) == 0x11223344 && Read(destination + 4) == Untouched,
                    "the second DMA write remains pending at 112 ns after the clock round trip");
                RunFor(1);
                Expect(Read(destination + 4) == 0x55667788,
                    "the second DMA write commits at 113 ns after the clock round trip");
                RunFor(37);
                Expect(Read(Done) == 1, "the round-trip transfer retires after its final bandwidth wait");

                Write(systemClock, 0); // Stay on 96 MHz FIRC while a new PLL configuration locks.
                Write(systemClock + 0x20, 0x00090311); // 96 MHz × 10 / 8 = 120 MHz; lock at 213334 ns.
                Write(systemClock, 1);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles);
                Write(Descriptor + 8, 8);
                RunFor(213_292);
                Write(softwareStart, 1);
                RunFor(41);
                Expect((Read(systemClock + 8) & 0x23) == 0 && Read(destination) == Untouched,
                    "the PLL lock and the first bandwidth wait are both pending one nanosecond before expiry");
                RunFor(1);
                Expect((Read(systemClock + 8) & 0x23) == pllActiveAndLocked && Read(destination) == 0x11223344,
                    "the PLL locks as the first DMA write commits");
                Expect(Read(Descriptor) == source + 4 && Read(destination + 4) == Untouched,
                    "the old bandwidth callback cannot release the new wait after the clock switch");
                RunFor(33);
                Expect(Read(Descriptor) == source + 4, "the second source read waits for four cycles at 120 MHz");
                RunFor(1);
                Expect(Read(Descriptor) == source + 8, "the second source read occurs at the next bandwidth deadline");
                RunFor(33);
                Expect(Read(destination + 4) == 0x55667788, "the second DMA write commits at the following bandwidth deadline");
            }

            private void CheckGuestStartBandwidth()
            {
                const ulong systemClock = 0x4007c000, softwareStart = Control + 0x20;
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const uint source = 0x50000200, destination = source + 4, data = 0x7abc1289;
                const uint wordTransfers = 0x02020000, fourCycles = 2u << 4;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var destinationWord = Untouched;
                var reads = 0;
                var writes = 0;
                ulong? start = null, readTime = null, writeTime = null;
                bus.Register(new WriteObserver(_ => { }, () =>
                {
                    reads++;
                    readTime = machine.ClockSource.CurrentValue.Ticks;
                    return data;
                }), new BusRangeRegistration(source, 4));
                bus.Register(new WriteObserver(value =>
                {
                    writes++;
                    writeTime = machine.ClockSource.CurrentValue.Ticks;
                    destinationWord = value;
                }, () => destinationWord), new BusRangeRegistration(destination, 4));

                machine.Reset();
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz DMA core clock.
                Write(DMAClockGate, 1);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles);
                Write(observations, 0);
                Write(observations + 4, 0);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 100;
                cpu.AssembleBlock(code, $@"
ldr r0, ={softwareStart}
ldr r1, ={destination}
ldr r2, ={observations}
movs r3, #1
.rept 230
nop
.endr
str r3, [r0]
.rept 300
nop
.endr
ldr r4, [r1]
str r4, [r2]
.rept 200
nop
.endr
ldr r4, [r1]
str r4, [r2, #4]
b .
");
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }

                cpu.AddHook(code, RecordStart);
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(code, RecordStart);
                }
                var delayToRead = readTime - start;
                Expect(delayToRead is >= 2340 and <= 2350,
                    $"DMA read follows the guest START store after its instructions, got {delayToRead} ns from entry");
                Expect(writeTime - readTime == 4_000 && reads == 1 && writes == 1 && Read(Done) == 1,
                    "the software-started DMA writes once after four active cycles from the source read");
                Expect(Read(observations) == Untouched && Read(observations + 4) == data,
                    $"the guest sees the old and new data around the bandwidth deadline, got {Read(observations):x} and {Read(observations + 4):x}");
            }

            public void CheckGuestRequestRelease(GuestRequestAdmission admission)
            {
                const ulong systemClock = 0x4007c000;
                const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20001000;
                const uint source = 0x50000200, destination = source + 4, data = 0x92acd5e2;
                const uint wordTransfers = 0x02020000, fourCycles = 2u << 4, disableRequests = 1u << 3;
                const int spi4ReceiveRequest = 66;
                var selectsRequest = admission == GuestRequestAdmission.Mux;
                var channel = selectsRequest ? 15u : 0u;
                var channelBit = 1u << (int)channel;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var reads = 0;
                var writes = 0;
                var destinationWord = Untouched;
                ulong? entryTime = null, readTime = null, writeTime = null;
                bus.Register(new WriteObserver(_ => { }, () =>
                {
                    reads++;
                    readTime = machine.ClockSource.CurrentValue.Ticks;
                    return data;
                }), new BusRangeRegistration(source, 4));
                bus.Register(new WriteObserver(value =>
                {
                    writes++;
                    writeTime = machine.ClockSource.CurrentValue.Ticks;
                    destinationWord = value;
                }, () => destinationWord), new BusRangeRegistration(destination, 4));

                machine.Reset();
                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz DMA core clock.
                Write(DMAClockGate, 1);
                WriteDescriptor(Descriptor + channel * 0x20, source, destination, wordTransfers, 1, 0, fourCycles | disableRequests);
                if(selectsRequest)
                {
                    Write(RequestEnable, channelBit);
                }
                else
                {
                    bus.WriteByte(Selector + channel, spi4ReceiveRequest);
                }
                dma.SetRequest(spi4ReceiveRequest, true);
                var initialRequestStatus = selectsRequest ? 0u : channelBit;
                Expect((Read(Control) & (Pause | (1u << 31))) == 0 && Read(RequestEnable) == (selectsRequest ? channelBit : 0)
                    && Read(RequestStatus) == initialRequestStatus && reads == 0,
                    "the idle, unpaused DMA waits for software to admit the held SPI4 request");
                for(var offset = 0u; offset < 16; offset += 4)
                {
                    Write(observations + offset, 0);
                }
                Write(vectors, 0x20003000);
                Write(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 100;
                // Follow the SDK's PAUSE sequence, or admit the request through a single register write while idle.
                var prepareRequest = admission == GuestRequestAdmission.PauseRelease ? $@"
ldr r3, ={Pause}
ldr r4, [r0]
orrs r4, r3
str r4, [r0]
wait_for_idle:
ldr r4, [r0]
cmp r4, #0
bmi wait_for_idle
ldr r4, [r0, #0x18]
orr r4, r4, #1
str r4, [r0, #0x18]
ldr r4, [r1]
str r4, [r2]
ldr r4, [r0, #0x1c]
str r4, [r2, #4]
ldr r4, [r0]
bics r4, r3
" : $@"
ldr r4, [r1]
str r4, [r2]
ldr r4, [r0, #0x1c]
str r4, [r2, #4]
movs r4, #{(selectsRequest ? spi4ReceiveRequest : 1)}
{(selectsRequest ? $"ldr r3, ={Selector + channel}" : "")}
";
                var (releaseWrite, instructionsBeforeRelease, operation) = admission switch
                {
                    GuestRequestAdmission.PauseRelease => ("str r4, [r0]", 249u, "PAUSE clear"),
                    GuestRequestAdmission.Enable => ("str r4, [r0, #0x18]", 238u, "REQEN write"),
                    GuestRequestAdmission.Mux => ("strb r4, [r3]", 239u, "CHMUX write"),
                    _ => throw new ArgumentOutOfRangeException(nameof(admission)),
                };
                cpu.AssembleBlock(entry, $@"
ldr r0, ={Control}
ldr r1, ={destination}
ldr r2, ={observations}
{prepareRequest}
.rept 230
nop
.endr
{releaseWrite}
.rept 300
nop
.endr
ldr r4, [r1]
str r4, [r2, #8]
.rept 200
nop
.endr
ldr r4, [r1]
str r4, [r2, #12]
b .
");
                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    entryTime = machine.ClockSource.CurrentValue.Ticks;
                }

                // Keep the existing MMIO watchpoints. The two timed guest loads must not synchronize the CPU.
                cpu.AddHook(entry, RecordEntry);
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(entry, RecordEntry);
                    dma.SetRequest(spi4ReceiveRequest, false);
                }

                Expect(Read(observations) == Untouched && Read(observations + 4) == initialRequestStatus,
                    "the initial request status and destination are unchanged before the guest admits the request");
                var delayToRead = readTime - entryTime;
                var expectedReleaseTime = instructionsBeforeRelease * 10UL;
                Expect(delayToRead >= expectedReleaseTime - 10 && delayToRead <= expectedReleaseTime + 20,
                    $"the DMA source read follows the guest {operation} after {instructionsBeforeRelease} instructions, got {delayToRead} ns from entry");
                var early = Read(observations + 8);
                var late = Read(observations + 12);
                Expect(early == Untouched && late == data,
                    $"guest loads before and after the {operation} bandwidth deadline see old and new data, got 0x{early:x} and 0x{late:x}");
                Expect(writeTime - readTime == 4_000 && reads == 1 && writes == 1 && Read(Done) == channelBit && Read(RequestEnable) == 0,
                    $"the held request writes once after four core cycles and applies DREQ, got {writeTime - readTime} ns");
            }

            public void CheckStoreMultiple()
            {
                const ulong cfsr = 0xe000ed28, hfsr = 0xe000ed2c;
                const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20001000;
                const uint source = 0x20002100, trace = 0x50000200;
                const uint first = 0x2a8165c3, second = 0x5278acfe;
                const uint wordTransfers = 0x02020000, disableRequests = 1u << 3, alwaysOn = 62;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var writes = new List<uint>();
                bus.Register(new WriteObserver(writes.Add), new BusRangeRegistration(trace, 8));

                CheckStores("scalar STR control", @"
str r1, [r0]
str r2, [r0, #4]
str r3, [r0, #8]
adds r0, #12");
                CheckStores("STMIA", "stmia.w r0!, {r1-r3}");

                void CheckStores(string operation, string stores)
                {
                    machine.Reset();
                    writes.Clear();
                    Write(DMAClockGate, 1);
                    Write(source, first);
                    Write(source + 4, second);
                    WriteDescriptor(Descriptor, source, trace, wordTransfers, 1, 0, disableRequests);
                    WriteDescriptor(Descriptor + 0x20, source + 4, trace + 4, wordTransfers, 1, 0, 0);
                    bus.WriteWord(Descriptor + 0x14, 0);
                    bus.WriteWord(Descriptor + 0x34, 0);
                    Write(Selector, alwaysOn);
                    Expect(Read(RequestEnable) == 0 && Read(RequestStatus) == 1 && writes.Count == 0,
                        $"{operation} begins with the held channel-0 request and neither channel started");

                    Write(vectors, 0x20003000);
                    Write(vectors + 4, entry | 1);
                    Write(observations, Untouched);
                    Write(observations + 4, Untouched);
                    Write(observations + 8, Untouched);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = 10;
                    cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, ={RequestEnable}
movs r1, #1
movs r2, #0
movs r3, #2
{stores}
ldr r4, ={observations}
str r0, [r4]
ldr r5, [r0]
str r5, [r4, #4]
mrs r5, ipsr
str r5, [r4, #8]
b .
");
                    cpu.IsHalted = false;
                    try
                    {
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                    }

                    Expect(Read(observations) == Done && Read(observations + 4) == 3,
                        $"{operation} finishes the register sequence and the following guest instructions, got writeback 0x{Read(observations):x} and DONE 0x{Read(observations + 4):x}");
                    Expect(Read(observations + 8) == 0 && Read(cfsr) == 0 && Read(hfsr) == 0,
                        $"{operation} completes in thread mode without a CPU fault");
                    Expect(Read(RequestEnable) == 0 && Read(RequestStatus) == 1 && !dma.ErrorIRQ.IsSet,
                        $"{operation} leaves the held request disabled by DREQ");
                    Expect(writes.Count == 2 && writes[0] == first && writes[1] == second,
                        $"{operation} commits one destination write per channel in register order, observed [{string.Join(", ", writes.ConvertAll(value => $"0x{value:x8}"))}]");
                }
            }

            public void CheckTransactionInitiator()
            {
                const ulong softwareStart = Control + 0x20;
                const uint vectors = 0x20000000, code = 0x20000100, observation = 0x20000500;
                const uint source = 0x50000200, destination = source + 4, data = 0x7abc1289;
                const uint wordTransfers = 0x02020000;
                var cpu = (CortexM)machine["sysbus.cpu"];
                IPeripheral sourceInitiator = null, destinationInitiator = null, guestInitiator = null;
                var sourceReads = 0;
                var destinationWrites = 0;
                var guestReads = 0;
                var destinationWord = Untouched;

                bus.Register(new WriteObserver(_ => { }, () =>
                {
                    sourceReads++;
                    bus.TryGetTransactionInitiator(out sourceInitiator);
                    return data;
                }), new BusRangeRegistration(source, 4));
                bus.Register(new WriteObserver(value =>
                {
                    destinationWrites++;
                    bus.TryGetTransactionInitiator(out destinationInitiator);
                    destinationWord = value;
                }, () =>
                {
                    guestReads++;
                    bus.TryGetTransactionInitiator(out guestInitiator);
                    return destinationWord;
                }), new BusRangeRegistration(destination, 4));

                machine.Reset();
                Write(DMAClockGate, 1);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, 0);
                Write(observation, Untouched);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(code, $@"
ldr r0, ={softwareStart}
ldr r1, ={destination}
ldr r2, ={observation}
movs r3, #1
str r3, [r0]
ldr r3, [r1]
str r3, [r2]
b .
");
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Expect(sourceReads == 1 && destinationWrites == 1 && guestReads == 1 && Read(Done) == 1
                    && Read(observation) == data, "guest START copies exactly one word before the guest load");
                Expect(ReferenceEquals(sourceInitiator, dma) && ReferenceEquals(destinationInitiator, dma),
                    $"DMA owns the nested bus read and write, got {sourceInitiator?.GetType().Name ?? "none"} and {destinationInitiator?.GetType().Name ?? "none"}");
                Expect(ReferenceEquals(guestInitiator, cpu), "the guest load after START is still initiated by the CPU");
            }

            public void CheckGuestBusErrors()
            {
                const ulong softwareStart = Control + 0x20, errors = Control + 0xc, errorEnable = Control + 0x10;
                const ulong cfsr = 0xe000ed28, hfsr = 0xe000ed2c;
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const uint source = 0x20002100, destination = 0x20002200, probe = 0x50000200;
                const uint wordTransfers = 0x02020000, doneInterrupt = 1u << 15, data = 0x2dad9ec3;
                const uint sourceChannel = 1, destinationChannel = 2, bothChannels = sourceChannel | destinationChannel;
                const uint sourceError = 0x80000200, destinationError = 0x80000101;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var probeReads = 0;
                var probeWrites = 0;
                var attemptedWord = Untouched;
                var committedWord = Untouched;
                bus.Register(new WriteObserver(value =>
                {
                    probeWrites++;
                    attemptedWord = value;
                    if(bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, dma))
                    {
                        throw new BusAccessException(BusAccessError.GenericError);
                    }
                    committedWord = value;
                }, () =>
                {
                    probeReads++;
                    if(bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, dma))
                    {
                        throw new BusAccessException(BusAccessError.GenericError);
                    }
                    return data;
                }), new BusRangeRegistration(probe, 4));

                machine.Reset();
                Write(DMAClockGate, 1);
                Write(source, data);
                Write(destination, Untouched);
                WriteDescriptor(Descriptor, probe, destination, wordTransfers, 1, 0, doneInterrupt);
                WriteDescriptor(Descriptor + 0x20, source, probe, wordTransfers, 1, 0, doneInterrupt);
                Write(errorEnable, bothChannels);
                Write(observations, Untouched);
                Write(observations + 4, Untouched);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(code, $@"
ldr r0, ={softwareStart}
ldr r1, ={Control}
ldr r2, ={observations}
movs r3, #{sourceChannel}
str r3, [r0]
ldr r3, [r1, #0x14]
str r3, [r2]
movs r3, #{destinationChannel}
str r3, [r0]
ldr r3, [r1, #0x14]
str r3, [r2, #4]
b .
");
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Expect(Read(observations) == sourceError && Read(observations + 4) == destinationError,
                    $"the guest instructions after START capture DMA SBE and DBE, got 0x{Read(observations):x} and 0x{Read(observations + 4):x}");
                Expect(Read(cfsr) == 0 && Read(hfsr) == 0, "neither DMA bus error sets a CPU fault status");
                Expect(probeReads == 1 && probeWrites == 1 && attemptedWord == data && committedWord == Untouched
                    && Read(destination) == Untouched, "the failed read and failed write each prevent a destination commit");
                Expect(Read(errors) == bothChannels && dma.ErrorIRQ.IsSet && Read(Done) == 0 && Read(Complete) == 0
                    && !dma.Connections[0].IsSet && !dma.Connections[1].IsSet,
                    "the DMA reports both failing channels on its error IRQ without completing either transfer");
            }

            public void CheckLowPowerEntry()
            {
                const uint source = 0x20002100, destination = 0x20002200, wordTransfers = 0x02020000;
                const uint eightCycles = 3u << 4, active = 1u << 31;
                const ulong softwareStart = Control + 0x20, otherDescriptor = Descriptor + 0x20;
                const uint vectors = 0x20000000, entry = 0x20000100, irqHandler = 0x20000200, result = 0x20003000;
                const int wakeIRQ = 17;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                Write(0x4007c000, 3); // 12 MHz SIRC.
                Write(0x4007c004, 0x000b0300); // 1 MHz core and 250 kHz fast bus.
                Write(DMAClockGate, 1);
                Write(source, 0x11223344);
                Write(source + 4, 0x55667788);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, eightCycles);
                WriteDescriptor(otherDescriptor, source + 4, destination + 4, wordTransfers, 1, 0, 0);

                Write(vectors, 0x20003f00);
                Write(vectors + 4, entry | 1);
                Write(vectors + (16 + wakeIRQ) * sizeof(uint), irqHandler | 1);
                cpu.VectorTableOffset = vectors;
                // Stock TLib treats a branch to itself as WFI. Stay awake after the real WFI returns.
                cpu.AssembleBlock(entry, $@"
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
wfi
ldr r0, ={result}
movs r1, #1
str r1, [r0]
awake:
nop
b.n awake
");
                cpu.AssembleBlock(irqHandler, "bx lr");
                Write(result, 0);
                Write(0xe000e100, 1u << wakeIRQ);
                Write(softwareStart, 3);
                Expect((Read(Control) & active) != 0 && Read(destination) == Untouched,
                    "channel 0 has performed its read, with channel 1 queued");

                machine.ScheduleAction(TimeInterval.FromMicroseconds(2u), _ => { });
                cpu.IsHalted = false;
                try
                {
                    RunFor(4000);
                    Expect(nvic.InDeepSleep.IsSet && scu.FastBusFrequency == 250_000 && (Read(Control) & active) != 0,
                        "WFI leaves the clocks active while the DMA holds the in-flight word");
                    RunFor(3999);
                    Expect(Read(destination) == Untouched, "the destination is unchanged before the bus wait expires");
                    RunFor(1);
                    Expect(Read(destination) == 0x11223344 && Read(Done) == 0 && scu.FastBusFrequency == 250_000,
                        "DMA writes the word and still holds the bus clocks through the final wait");
                    RunFor(7999);
                    Expect(Read(Done) == 0 && scu.FastBusFrequency == 250_000, "retirement is pending one nanosecond before the deadline");
                    RunFor(1);
                    Expect(Read(Done) == 1 && scu.FastBusFrequency == 0 && Read(destination + 4) == Untouched
                        && (Read(softwareStart) & 2) != 0, "retirement admits DeepSleep and preserves the queued grant");
                    RunFor(20_000);
                    Expect(Read(result) == 0 && Read(destination + 4) == Untouched, "the queued transfer remains suspended in DeepSleep");
                    Write(0xe000e200, 1u << wakeIRQ);
                    RunFor(20_000);
                    Expect(Read(result) == 1 && Read(Done) == 3 && Read(destination + 4) == 0x55667788,
                        "wake resumes the original instruction stream and the queued transfer");
                    Expect(!nvic.InDeepSleep.IsSet && scu.FastBusFrequency == 250_000,
                        "the core and fast bus remain awake before DMA initiates the next sleep request");
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                CheckClockGateFromTransfer(scu);
                CheckClockGateWithinBurst();
            }

            private void CheckClockGateFromTransfer(YuntuSystemClock scu)
            {
                const uint source = 0x50000000, wordTransfers = 0x02020004, active = 1u << 31;
                const ulong softwareStart = Control + 0x20;
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var reads = 0;
                bus.Register(new WriteObserver(_ => { }, () =>
                {
                    if(++reads == 1)
                    {
                        pcu.OnGPIO(0, true);
                        Expect(scu.FastBusFrequency != 0, "the active DMA read defers the low-power acknowledgement");
                        return 0;
                    }
                    return 1;
                }), new BusRangeRegistration(source, 8));

                Write(Done, 3);
                WriteDescriptor(Descriptor, source, (uint)DMAClockGate, wordTransfers, 1, 0, 0);
                Write(Descriptor + 8, 8);
                Write(Descriptor + 0x14, 0x10000); // Both words target IPC.CTRL8.
                Write(softwareStart, 1);
                Expect(Read(DMAClockGate) == 0 && scu.FastBusFrequency == 0 && !scu.IsPowerDown && reads == 1 &&
                    Read(Descriptor) == source + 4 && Read(Done) == 0 && (Read(Control) & active) != 0,
                    "the first DMA write closes its clock gate and admits DeepSleep with the transfer suspended");
                RunFor(10_000);
                Expect(reads == 1 && Read(DMAClockGate) == 0 && Read(Done) == 0,
                    "DMA performs no later accesses in DeepSleep");
                pcu.OnGPIO(0, false);
                Expect(scu.FastBusFrequency != 0 && reads == 1 && Read(DMAClockGate) == 0,
                    "waking the chip leaves the suspended DMA behind its own gate");
                Write(DMAClockGate, 1);
                Expect(reads == 2 && Read(Descriptor) == source + 8 && Read(Done) == 1 && (Read(Control) & active) == 0,
                    "reopening the gate resumes the second word without replaying the first");
            }

            private void CheckClockGateWithinBurst()
            {
                const uint source = 0x50000100, destination = source + 0x20, burstTransfers = 0x04040010;
                const uint wordPattern = 0x13570000, active = 1u << 31;
                const ulong softwareStart = Control + 0x20;
                var reads = 0;
                var writes = 0;
                var stopAfterRead = 0;
                bus.Register(new WriteObserver(_ => { }, () =>
                {
                    if(++reads == stopAfterRead)
                    {
                        Write(DMAClockGate, 0);
                    }
                    return wordPattern + (uint)reads;
                }), new BusRangeRegistration(source, 16));
                bus.Register(new WriteObserver(value =>
                {
                    Expect(value == wordPattern + (uint)++writes, "resumed burst writes each captured word once in order");
                    if(writes == 2)
                    {
                        Write(DMAClockGate, 0);
                    }
                }), new BusRangeRegistration(destination, 16));

                CheckBurst(2);
                CheckBurst(4);

                void CheckBurst(int readDeadline)
                {
                    reads = writes = 0;
                    stopAfterRead = readDeadline;
                    Write(Done, 1);
                    WriteDescriptor(Descriptor, source, destination, burstTransfers, 1, 0, 0);
                    Write(Descriptor + 8, 16);
                    Write(Descriptor + 0x14, 0x10010);
                    Write(softwareStart, 1);
                    Expect(Read(DMAClockGate) == 0 && reads == readDeadline && writes == 0 && Read(Done) == 0 &&
                        Read(Descriptor) == (readDeadline == 4 ? source + 16 : source),
                        "a gate change during a source burst holds its next read or write");
                    Write(DMAClockGate, 1);
                    Expect(Read(DMAClockGate) == 0 && reads == 4 && writes == 2 && Read(Done) == 0 &&
                        Read(Descriptor + 0x10) == destination,
                        "DMA resumes the staged source and stops again during the destination burst");
                    Write(DMAClockGate, 1);
                    Expect(Read(DMAClockGate) == 1 && reads == 4 && writes == 4 && Read(Done) == 1 &&
                        Read(Descriptor + 0x10) == destination + 16 && (Read(Control) & active) == 0,
                        "the remaining writes retire the same descriptor without replaying completed beats");
                }
            }

            public void CheckBursts()
            {
                const uint source = 0x20002100, destination = 0x20002200;
                const uint burstToBurst = 0x04050020, burstToByte = 0x05000020;
                const uint doneInterrupt = 1u << 15, fourCycles = 2u << 4;
                const ulong softwareStart = Control + 0x20, systemClock = 0x4007c000;

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                Write(DMAClockGate, 1);
                for(var offset = 0u; offset < 128; offset += 4)
                {
                    Write(source + offset, Pattern(offset));
                    Write(destination + offset, Untouched);
                }

                WriteDescriptor(Descriptor, source, destination, burstToBurst, 1, 0, doneInterrupt | fourCycles);
                Write(Descriptor + 8, 64);
                Write(Descriptor + 0x14, 0x10040);
                Write(softwareStart, 1);
                Write(source, 0); // The first 16-byte group was already read at the grant.
                RunFor(7999);
                Expect(Read(destination) == Untouched, "two source bursts are needed before the first destination burst");
                RunFor(1);
                CheckPacked(0, 0);
                Expect(Read(destination + 32) == Untouched && Read(destination + 64) == Untouched && Read(Done) == 0,
                    "the first write burst preserves the stride gap and leaves the DMA active");
                RunFor(12_000);
                CheckPacked(64, 64);
                Expect(Read(Done) == 0, "the second burst completes its final bandwidth wait");
                RunFor(4000);
                Expect(Read(Done) == 1 && DMACompletionIRQ && Read(Descriptor) == source + 128 &&
                    Read(Descriptor + 0x10) == destination + 128, "addresses advance once per configured source or destination group");

                Write(Done, 1);
                Write(Complete, 1);
                WriteDescriptor(Descriptor, source + 32, destination, burstToByte, 1, 0, doneInterrupt);
                Write(Descriptor + 8, 64);
                Write(Descriptor + 0x14, 0x10001);
                Write(softwareStart, 1);
                for(var offset = 0u; offset < 64; offset += 4)
                {
                    Expect(Read(destination + offset) == Pattern(32 + offset), "a 32-byte read feeds consecutive byte writes in order");
                }
                Expect(Read(Done) == 1 && Read(Descriptor) == source + 96 && Read(Descriptor + 0x10) == destination + 64,
                    "byte writes consume both 32-byte bursts and update the descriptor");
                CheckLoopOffsets();
                CheckAddressModulo();

                void CheckPacked(uint target, uint first)
                {
                    for(var offset = 0u; offset < 16; offset += 4)
                    {
                        Expect(Read(destination + target + offset) == Pattern(first + offset) &&
                            Read(destination + target + 16 + offset) == Pattern(first + 32 + offset),
                            "destination burst packs two source bursts in address order");
                    }
                }

                static uint Pattern(uint offset) => 0x76543210 + offset * 0x10101;
            }

            private void CheckLoopOffsets()
            {
                const uint source = 0x20002700, destination = 0x20002800;
                const uint wordTransfers = 0x02020000, doneInterrupt = 1u << 15, loopOffsetEnable = 1u << 10;
                const uint sourceOffsetEnable = 1u << 31, destinationOffsetEnable = 1u << 30;
                const uint offsetMask = 0x3ffffc00, loopBytes = 8, wideByteCount = 1028;
                const ulong softwareStart = Control + 0x20;

                for(var offset = 0u; offset < 16; offset += 4)
                {
                    Write(source + offset, Pattern(offset));
                }
                Write(Control, loopOffsetEnable);
                CheckOffset(sourceOffsetEnable, -4, sourceStride: 4, destinationStride: 8);
                CheckOffset(destinationOffsetEnable, 4, sourceStride: 8, destinationStride: 12);

                Write(Done, 1);
                Write(Complete, 1);
                Write(destination + wideByteCount - 4, Untouched);
                Write(destination + wideByteCount, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, doneInterrupt);
                Write(Descriptor + 8, wideByteCount);
                Write(softwareStart, 1);
                Expect(Read(destination + wideByteCount - 4) == Pattern(0) && Read(destination + wideByteCount) == Untouched
                    && Read(Descriptor + 0x10) == destination + wideByteCount && Read(Done) == 1 && DMACompletionIRQ,
                    "LOEN keeps the wide byte count when both offset enables are clear");

                void CheckOffset(uint enable, int adjustment, uint sourceStride, uint destinationStride)
                {
                    Write(Done, 1);
                    Write(Complete, 1);
                    for(var offset = 0u; offset < 20; offset += 4)
                    {
                        Write(destination + offset, Untouched);
                    }
                    WriteDescriptor(Descriptor, source, destination, wordTransfers | 4, 2, 0, doneInterrupt);
                    Write(Descriptor + 8, enable | ((unchecked((uint)adjustment) << 10) & offsetMask) | loopBytes);
                    Write(Descriptor + 0xc, unchecked(0u - 2 * sourceStride));
                    Write(Descriptor + 0x18, unchecked(0u - 2 * destinationStride));

                    Write(softwareStart, 1);
                    Expect(Read(destination) == Pattern(0) && Read(destination + 4) == Pattern(4) && Read(destination + 8) == Untouched,
                        "the first trigger transfers two words before applying its loop offset");
                    Expect(Read(Descriptor) == source + sourceStride && Read(Descriptor + 0x10) == destination + destinationStride
                        && bus.ReadWord(Descriptor + 0x16) == 1 && Read(Done) == 0 && !DMACompletionIRQ,
                        "the signed minor-loop offset updates only its selected cursor before terminal adjustment");

                    Write(softwareStart, 1);
                    Expect(Read(destination + destinationStride) == Pattern(sourceStride)
                        && Read(destination + destinationStride + 4) == Pattern(sourceStride + 4),
                        "the second trigger uses both adjusted cursor values");
                    if(destinationStride > loopBytes)
                    {
                        Expect(Read(destination + loopBytes) == Untouched, "a destination-only offset preserves the stride gap");
                    }
                    Expect(Read(Descriptor) == source && Read(Descriptor + 0x10) == destination
                        && bus.ReadWord(Descriptor + 0x16) == 2 && Read(Done) == 1 && DMACompletionIRQ,
                        "the terminal source and destination adjustments restore both cursors after the last minor loop");
                }

                static uint Pattern(uint offset) => 0xa1b2c300 + offset;
            }

            private void CheckAddressModulo()
            {
                const uint source = 0x20002d10, destination = 0x20002e40;
                const uint wordTransfers = 0x02020004, sourceModulo16 = 4u << 27, destinationModulo32 = 5u << 19;
                const uint doneInterrupt = 1u << 15;
                const ulong softwareStart = Control + 0x20;
                var data = new uint[] { 0x11223344, 0x55667788, 0x99aabbcc, 0xddeeff00 };

                for(var index = 0; index < data.Length; ++index)
                {
                    Write(source + 4u * (uint)index, data[index]);
                }
                for(var offset = 0u; offset <= 32; offset += 4)
                {
                    Write(destination + offset, Untouched);
                }
                Write(destination - 4, Untouched);
                Write(Control, 0);
                Write(Done, 1);
                Write(Complete, 1);
                WriteDescriptor(Descriptor, source + 12, destination + 4,
                    wordTransfers | sourceModulo16 | destinationModulo32, 2, 0, doneInterrupt);
                Write(Descriptor + 8, 12);
                bus.WriteWord(Descriptor + 0x14, 0xfffc); // DOFF = -4.

                Write(softwareStart, 1);
                Expect(Read(destination + 4) == data[3] && Read(destination) == data[0] && Read(destination + 28) == data[1],
                    "the forward source wraps at 16 bytes and the reverse destination wraps at 32 bytes");
                Expect(Read(Descriptor) == source + 8 && Read(Descriptor + 0x10) == destination + 24
                    && bus.ReadWord(Descriptor + 0x16) == 1 && Read(Done) == 0 && !DMACompletionIRQ,
                    "the next minor loop retains the independently wrapped cursors");

                Write(softwareStart, 1);
                Expect(Read(destination + 24) == data[2] && Read(destination + 20) == data[3] && Read(destination + 16) == data[0],
                    "the next minor loop starts at the retained cursors and wraps the source again");
                Expect(Read(destination - 4) == Untouched && Read(destination + 8) == Untouched
                    && Read(destination + 12) == Untouched && Read(destination + 32) == Untouched,
                    "the destination keeps the neighboring words and unused slots untouched");
                Expect(Read(Descriptor) == source + 4 && Read(Descriptor + 0x10) == destination + 12
                    && bus.ReadWord(Descriptor + 0x16) == 2 && Read(Done) == 1 && DMACompletionIRQ,
                    "the last minor loop preserves both ring cursors and completes the block");
            }

            public void CheckRepeatedRequests()
            {
                const uint source = 0x20002100, destination = 0x20002200;
                const uint pulseSource = 54, heldSource = 62, wordTransfers = 0x02020004;
                const uint doneInterrupt = 1u << 15, disableRequest = 1u << 3;
                const ulong systemClock = 0x4007c000, otherDescriptor = Descriptor + 0x20;

                Write(systemClock, 3); // 12 MHz SIRC.
                Write(systemClock + 4, 0x000b0300); // 1 MHz core.
                Write(DMAClockGate, 1);
                for(var offset = 0u; offset < 24; offset += 4)
                {
                    Write(source + offset, 0x12345600 + offset);
                    Write(destination + offset, Untouched);
                }
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 2, 0, doneInterrupt);
                Write(Selector, pulseSource);
                Write(RequestEnable, 1);
                dma.PulseRequest((int)pulseSource);
                dma.PulseRequest((int)pulseSource);
                Expect(Read(Done) == 1 && Read(Descriptor + 0x14) == 0x20004 &&
                    Read(Complete) == 1 && DMACompletionIRQ && Read(RequestEnable) == 1,
                    "DREQ=0 completes the block, reloads TCNT and keeps the request enabled");
                Write(Complete, 1);
                dma.PulseRequest((int)pulseSource);
                Expect(Read(Done) == 0 && Read(Descriptor + 0x14) == 0x10004 && Read(destination + 8) == 0x12345608 &&
                    Read(destination + 12) == Untouched && !DMACompletionIRQ,
                    "the first pulse of the next block clears DONE and advances only one minor loop");
                dma.PulseRequest((int)pulseSource);
                Expect(Read(Done) == 1 && DMACompletionIRQ && Read(destination + 12) == 0x1234560c,
                    "the second block completes and raises IRQ again without a software clear of DONE");

                Write(RequestEnable, 0);
                Write(Complete, 1);
                WriteDescriptor(Descriptor, source + 16, destination + 16, wordTransfers, 1, 0, doneInterrupt | disableRequest);
                Write(RequestEnable, 1);
                dma.PulseRequest((int)pulseSource);
                dma.PulseRequest((int)pulseSource);
                Expect(Read(Done) == 1 && Read(RequestEnable) == 0 && Read(RequestStatus) == 0 &&
                    Read(destination + 16) == 0x12345610 && Read(destination + 20) == Untouched,
                    "DREQ=1 disables the next request and does not hold a pulse while disabled");
                Write(RequestEnable, 1);
                Expect(Read(destination + 20) == Untouched, "reenabling does not resurrect a discarded pulse");
                dma.PulseRequest((int)pulseSource);
                Expect(Read(destination + 20) == 0x12345614 && Read(RequestEnable) == 0,
                    "a new pulse runs after reenabling, even with the preceding DONE set");

                Write(Complete, 1);
                Write(destination + 4, Untouched);
                Write(destination + 8, Untouched);
                Write(destination + 12, Untouched);
                WriteDescriptor(Descriptor, source, destination, 0x02020000, 1, 0, doneInterrupt);
                WriteDescriptor(otherDescriptor, source + 4, destination + 12, wordTransfers, 1, 0, disableRequest);
                Write(Selector, heldSource | (pulseSource << 8));
                Write(RequestEnable, 3);
                Expect(Read(Done) == 1 && Read(destination + 4) == Untouched, "the held level completes the first block and yields");
                dma.PulseRequest((int)pulseSource);
                Expect(Read(Done) == 3 && Read(destination + 12) == 0x12345604,
                    "another channel can run while the held source waits for arbitration");
                RunFor(250);
                Write(DMAClockGate, 0);
                RunFor(5000);
                Write(DMAClockGate, 1);
                RunFor(749);
                Expect(Read(destination + 4) == Untouched, "the repeat arbitration wait retains a fractional cycle across the gate");
                RunFor(1);
                Expect(Read(destination + 4) == 0x12345600 && Read(destination + 8) == Untouched,
                    "the next held block completes on the next active core cycle");
                Write(RequestEnable, 0);
                RunFor(2000);
                Expect(Read(destination + 8) == Untouched, "disabling the request stops the held source between blocks");

                const uint fourCycles = 2u << 4;
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                Write(destination + 8, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles);
                Write(Selector, pulseSource);
                Write(RequestEnable, 1);
                dma.PulseRequest((int)pulseSource);
                RunFor(1000);
                dma.PulseRequest((int)pulseSource);
                Expect(Read(RequestStatus) == 1 && Read(destination) == Untouched, "a pulse is latched while a bandwidth wait is active");
                RunFor(7000);
                Expect(Read(RequestStatus) == 0 && Read(destination) == 0x12345600 && Read(destination + 4) == Untouched,
                    "retiring the first block preserves the pulse and starts the second block");
                RunFor(8000);
                Expect(Read(destination + 4) == 0x12345604 && Read(destination + 8) == Untouched && (Read(Done) & 1) != 0,
                    "the latched pulse completes exactly one more block");

                const ulong triggerCounter = Descriptor + 0x16, triggerCounterReload = Descriptor + 0x1e;
                const ulong halfComplete = Control + 8;
                const uint halfInterrupt = 1u << 14;
                Write(Done, 3);
                Write(Complete, 1);
                Write(destination, Untouched);
                Write(destination + 4, Untouched);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, fourCycles | doneInterrupt | halfInterrupt);
                dma.PulseRequest((int)pulseSource);
                RunFor(7_999);
                // Only TCNTRV changes during the final BWC wait, after the destination write.
                bus.WriteWord(triggerCounterReload, 2);
                Expect(Read(destination) == 0x12345600 && bus.ReadWord(triggerCounterReload) == 2 &&
                    bus.ReadWord(triggerCounter) == 1 && Read(Done) == 0 && Read(Complete) == 0 && !DMACompletionIRQ,
                    "writing TCNTRV leaves the active block and its completion deadline unchanged");
                RunFor(1);
                Expect(bus.ReadWord(triggerCounter) == 2 && Read(Done) == 1 && Read(Complete) == 1 &&
                    Read(halfComplete) == 0 && DMACompletionIRQ,
                    "the last trigger reloads the updated TCNTRV and signals completion");
                Write(Complete, 1);
                dma.PulseRequest((int)pulseSource);
                RunFor(8_000);
                Expect(Read(destination + 4) == 0x12345604 && Read(destination + 8) == Untouched &&
                    bus.ReadWord(triggerCounter) == 1 && Read(Done) == 0 && Read(Complete) == 0 &&
                    Read(halfComplete) == 1 && DMACompletionIRQ,
                    "the first pulse of the resized block raises only a half-completion IRQ");
                Write(halfComplete, 1);
                Expect(!DMACompletionIRQ, "acknowledging half-completion releases the IRQ");
                dma.PulseRequest((int)pulseSource);
                RunFor(8_000);
                Expect(Read(destination + 8) == 0x12345608 && bus.ReadWord(triggerCounter) == 2 &&
                    Read(Done) == 1 && Read(Complete) == 1 && DMACompletionIRQ,
                    "the second pulse completes the resized block and raises the next IRQ");
                Write(Complete, 1);

                const uint linkEnable = 1u << 15, linkToFirst = linkEnable | 1u << 9, linkToSecond = linkEnable | 2u << 9;
                const uint firstLinkedDestination = destination + 0x20, secondLinkedDestination = destination + 0x24;
                const ulong firstLinkedDescriptor = Descriptor + 0x20, secondLinkedDescriptor = Descriptor + 0x40;
                Write(RequestEnable, 0);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, linkToFirst | 1, 0, 0);
                bus.WriteWord(triggerCounterReload, (ushort)(linkToSecond | 2));
                WriteDescriptor(firstLinkedDescriptor, source + 8, firstLinkedDestination, wordTransfers, 1, 0, 0);
                WriteDescriptor(secondLinkedDescriptor, source + 12, secondLinkedDestination, wordTransfers, 1, 0, 0);
                Write(RequestEnable, 1);
                dma.PulseRequest((int)pulseSource);
                Expect(bus.ReadWord(triggerCounter) == (linkToSecond | 2),
                    "the completed block copies the full TCNTRV, including LKEN and LKCH, to TCNT");
                Expect(bus.ReadWord(Descriptor + 0x14) == 4, "the full counter reload preserves DOFF");

                WriteDescriptor(firstLinkedDescriptor, source + 8, firstLinkedDestination, wordTransfers, 1, 0, 0);
                WriteDescriptor(secondLinkedDescriptor, source + 12, secondLinkedDestination, wordTransfers, 1, 0, 0);
                Write(firstLinkedDestination, Untouched);
                Write(secondLinkedDestination, Untouched);
                dma.PulseRequest((int)pulseSource);
                Expect(bus.ReadWord(triggerCounter) == (linkToSecond | 1), "the next block decrements the reloaded trigger count");
                Expect(Read(firstLinkedDestination) == Untouched && Read(secondLinkedDestination) == 0x1234560c,
                    "the next block uses the reloaded link target");

                const ulong softwareStart = Control + 0x20, csr = Descriptor + 0x1c, otherCsr = otherDescriptor + 0x1c;
                const uint doneFlag = 1u << 1, bothChannels = 3;
                Write(RequestEnable, 0);
                Write(Done, 7);
                Write(Complete, 7);
                WriteDescriptor(Descriptor, source, destination, wordTransfers, 1, 0, doneInterrupt);
                WriteDescriptor(otherDescriptor, source + 4, destination + 4, wordTransfers, 1, 0, doneInterrupt);
                Write(softwareStart, bothChannels);
                Expect(Read(Done) == bothChannels && Read(Complete) == bothChannels && DMACompletionIRQ,
                    "both descriptors report DONE and pending completion");

                bus.WriteWord(triggerCounterReload, 0);
                Expect(Read(Done) == bothChannels && (bus.ReadWord(csr) & doneFlag) != 0,
                    "a halfword write to TCNTRV leaves the neighboring CSR.DONE intact");
                bus.WriteWord(csr, 0);
                Expect(Read(Done) == 2 && bus.ReadWord(csr) == 0 && (bus.ReadWord(otherCsr) & doneFlag) != 0,
                    "clearing a completed CTS with a CSR halfword write clears only its own DONE");
                Expect(Read(Complete) == bothChannels && DMACompletionIRQ,
                    "clearing CSR.DONE leaves the separate completion flag and IRQ pending");
                bus.WriteByte(csr, (byte)doneFlag);
                Expect(Read(Done) == 2 && (bus.ReadWord(csr) & doneFlag) == 0,
                    "software cannot set DONE with a CSR byte write");

                Write(Done, 2);
                Expect(Read(Done) == 0 && (bus.ReadWord(otherCsr) & doneFlag) == 0 && Read(Complete) == bothChannels,
                    "the global write-one-to-clear register shares the DONE state without acknowledging completion");
            }

            private sealed class WriteObserver : IDoubleWordPeripheral, IBytePeripheral
            {
                public WriteObserver(Action<uint> observe, Func<uint> read = null)
                {
                    this.observe = observe;
                    this.read = read;
                }

                public uint ReadDoubleWord(long offset) => read?.Invoke() ?? 0;
                public void WriteDoubleWord(long offset, uint value) => observe(value);
                public byte ReadByte(long offset) => 0;
                public void WriteByte(long offset, byte value) => observe(value);
                public void Reset() { }

                private readonly Action<uint> observe;
                private readonly Func<uint> read;
            }

            private void WriteDescriptor(ulong address, uint source, uint destination, uint widths, uint iterations,
                uint nextDescriptor, uint control)
            {
                Write(address, source);
                Write(address + 4, widths);
                Write(address + 8, 4);
                Write(address + 0xc, 0);
                Write(address + 0x10, destination);
                Write(address + 0x14, (iterations << 16) | 4);
                Write(address + 0x18, nextDescriptor);
                Write(address + 0x1c, (iterations << 16) | control);
            }

            public void CheckGPIOEdges()
            {
                Write(DMAClockGate, 1);
                var modes = new uint[] { RisingEdge, FallingEdge, BothEdges, RisingEdge, FallingEdge };
                for(var port = 0; port < modes.Length; port++)
                {
                    CheckGPIOPort(port, modes[port]);
                }

                var gpio = GPIOPort(0);
                gpio.OnGPIO(Pin, false);
                StartTransfer(GPIOABase + Input, GPIORequestBase, count: 1);
                Write(GPIOABase + PinConfig, RisingIRQ);
                gpio.OnGPIO(Pin, true);
                Expect(gpio.IRQ.IsSet && Read(Destination) == Untouched,
                    "GPIO IRQ mode signals the GPIO line without a DMA request");
                Write(GPIOABase + PinConfig, 0);
                Write(GPIOABase + PinFlags, PinBit);
                gpio.OnGPIO(Pin, false);

                Write(Control, Pause);
                Write(GPIOABase + PinConfig, RisingEdge);
                gpio.OnGPIO(Pin, true);
                Expect(Read(Destination) == Untouched && Read(RequestStatus) == 1,
                    "A rising edge queues a single request while DMA is paused");
                Write(Control, 0);
                Expect(Read(Destination) == PinBit && Read(Complete) == 1 && Read(RequestStatus) == 0,
                    "Resuming DMA completes the pending transfer and consumes the request");

                gpio.OnGPIO(Pin, false);
                StartTransfer(GPIOABase + Input, GPIORequestBase, count: 1);
                Write(Control, Pause);
                gpio.OnGPIO(Pin, true);
                Write(Selector, GPIORequestBase + 1);
                Expect(Read(RequestStatus) == 0, "Changing selector discards the prior edge");
                Write(Control, 0);
                Expect(Read(Destination) == Untouched, "A request for the old selector remains discarded");

                gpio.OnGPIO(Pin, false);
                Write(Selector, GPIORequestBase);
                Write(Control, Pause);
                gpio.OnGPIO(Pin, true);
                Write(RequestEnable, 0);
                Expect(Read(RequestStatus) == 0, "Disabling the channel discards the prior edge");
                Write(RequestEnable, 1);
                Write(Control, 0);
                Expect(Read(Destination) == Untouched, "The discarded request stays cleared after enabling the channel");

                Write(GPIOABase + PinConfig, 0);
                Write(GPIOABase + PinFlags, PinBit);
                CheckGPIOLevelInterrupts(gpio);
                CheckGPIOResetDuringOutput(gpio);
            }

            private void CheckGPIOResetDuringOutput(YuntuGPIO gpio)
            {
                const ulong outputEnable = GPIOABase + 0x14;
                Write(RequestEnable, 0);
                Write(GPIOClock, 1);
                gpio.OnGPIO(Pin, false);
                Write(outputEnable, PinBit);
                Write(GPIOABase + PinConfig, RisingEdge);
                gpio.OutputsChanged += ResetOnRise;
                Write(GPIOABase, PinBit);
                Expect(Read(GPIOABase + PinFlags) == 0 && Read(RequestEnable) == 1 &&
                    Read(Destination) == Untouched, "the old output edge cannot trigger a descriptor armed after GPIO reset");
                gpio.OnGPIO(Pin, true);
                Expect((Read(Destination) & PinBit) != 0 && Read(Complete) == 1,
                    "a fresh input edge after GPIO reset completes the descriptor");

                void ResetOnRise(uint levels)
                {
                    if((levels & PinBit) == 0) return;
                    gpio.OutputsChanged -= ResetOnRise;
                    Write(GPIOClock, 3);
                    Write(GPIOClock, 1);
                    Write(GPIOABase + PinConfig, RisingEdge);
                    StartTransfer(GPIOABase + Input, GPIORequestBase, count: 1);
                }
            }

            private void CheckGPIOLevelInterrupts(YuntuGPIO gpio)
            {
                const int pin = 3;
                const uint bit = 1u << pin, invert = 1u << 4, lowIRQ = 8, highIRQ = 12;
                const ulong config = GPIOABase + 0x80 + 4 * pin;
                const ulong input = GPIOABase + Input, flags = GPIOABase + PinFlags;

                SelectGPIO(0, pin);
                gpio.OnGPIO(pin, false);
                Write(config, highIRQ);
                Expect((Read(flags) & bit) == 0 && !gpio.IRQ.IsSet,
                    "GPIO high-level IRQ is inactive for a low input");
                gpio.OnGPIO(pin, true);
                Expect((Read(input) & bit) != 0 && (Read(flags) & bit) != 0 && gpio.IRQ.IsSet,
                    "GPIO high input sets PIFR and asserts its level IRQ");
                gpio.OnGPIO(pin, false);
                Expect((Read(flags) & bit) != 0 && gpio.IRQ.IsSet,
                    "GPIO level detection remains latched after the input changes");
                Write(flags, bit);
                Expect((Read(flags) & bit) == 0 && !gpio.IRQ.IsSet,
                    "GPIO W1C clears the high-level IRQ after its input goes low");

                Write(config, invert);
                gpio.OnGPIO(pin, true);
                Expect((Read(input) & bit) == 0 && !gpio.IRQ.IsSet,
                    "GPIO INVE gives a stable logical low before the level IRQ is configured");
                Write(config, invert | lowIRQ);
                Expect((Read(flags) & bit) != 0 && gpio.IRQ.IsSet,
                    "GPIO low-level IRQ asserts on an already active inverted input");
                Write(flags, bit);
                RunFor(1_000);
                Expect((Read(flags) & bit) != 0 && gpio.IRQ.IsSet,
                    "GPIO low level still sets PIFR and asserts IRQ after W1C without a pin edge");
                gpio.OnGPIO(pin, false);
                Write(flags, bit);
                Expect((Read(input) & bit) != 0 && (Read(flags) & bit) == 0 && !gpio.IRQ.IsSet,
                    "GPIO W1C clears the low-level IRQ after its inverted input goes high");
                Write(config, 0);
            }

            public void CheckGPIOFilter()
            {
                Write(DMAClockGate, 1);
                var gpio = GPIOPort(0);
                const uint filterClock = 0xb0201; // SIRC divided by 12 gives a 1 MHz filter clock.
                const uint fourSamples = 0x3010000;
                Write(GPIOClock, filterClock);
                CheckGPIOFilterRearm(gpio, filterClock, fourSamples);
                CheckGPIOPadInputs(gpio, fourSamples);
                CheckGPIOPadOutput(gpio);
                SelectGPIO(0, Pin);
                StartTransfer(GPIOABase + Input, GPIORequestBase, count: 1);
                Write(GPIOABase + PinConfig, fourSamples | RisingEdge);
                gpio.OnGPIO(Pin, true);
                RunFor(3000);
                Expect(Read(GPIOABase + Input) == 0 && Read(GPIOABase + PinFlags) == 0 && Read(Destination) == Untouched,
                    "Three stable samples do not qualify a four-sample filter");
                gpio.OnGPIO(Pin, false);
                RunFor(8000);
                Expect(Read(GPIOABase + Input) == 0 && Read(GPIOABase + PinFlags) == 0 && !DMACompletionIRQ,
                    "The short pulse left PDIR, PIFR and DMA completion clear");

                gpio.OnGPIO(Pin, true);
                RunFor(2000);
                Write(GPIOClock, filterClock & ~1u);
                RunFor(20000);
                Expect(Read(GPIOABase + Input) == 0 && Read(GPIOABase + PinFlags) == 0 && Read(Destination) == Untouched,
                    "Gating the GPIO clock suspends qualification");
                Write(GPIOClock, filterClock);
                RunFor(1900);
                Expect(Read(GPIOABase + Input) == 0 && Read(Destination) == Untouched,
                    "Resuming the clock preserves the remaining samples");
                RunFor(200);
                Expect(Read(GPIOABase + Input) == PinBit && Read(GPIOABase + PinFlags) == PinBit &&
                    Read(Destination) == PinBit && DMACompletionIRQ && !gpio.IRQ.IsSet,
                    "Qualified rising edge updates PDIR, sets PIFR and completes the DMA transfer");

                Write(GPIOABase + PinFlags, PinBit);
                Write(GPIOABase + PinConfig, fourSamples | FallingIRQ);
                gpio.OnGPIO(Pin, false);
                RunFor(3900);
                Expect(Read(GPIOABase + Input) == PinBit && Read(GPIOABase + PinFlags) == 0 && !gpio.IRQ.IsSet,
                    "Three samples have not qualified the falling edge");
                RunFor(200);
                Expect(Read(GPIOABase + Input) == 0 && Read(GPIOABase + PinFlags) == PinBit && gpio.IRQ.IsSet,
                    "Qualified falling edge updates PDIR and asserts GPIO IRQ");
                CheckGPIOFractionalFilter(gpio);
                CheckGPIOFilterSourceSwitch();
                CheckGPIOSoftwareReset();
                CheckGPIOPowerDown();
            }

            private void CheckGPIOFilterRearm(YuntuGPIO gpio, uint filterClock, uint fourSamples)
            {
                const int pin = 12;
                const ulong config = GPIOABase + 0x80 + pin * 4;
                const uint bit = 1u << pin;
                // Register first so the input changes while the old one-shot expiry is queued.
                var bounce = new LimitTimer(machine.ClockSource, 1_000_000, gpio, "GPIO input bounce",
                    limit: 4, workMode: WorkMode.OneShot, eventEnabled: true);
                SelectGPIO(0, pin);
                gpio.OnGPIO(pin, false);
                foreach(var gated in new[] { false, true })
                {
                    void Rearm()
                    {
                        if(gated) Write(GPIOClock, filterClock & ~1u);
                        gpio.OnGPIO(pin, false);
                        gpio.OnGPIO(pin, true);
                    }
                    bounce.LimitReached += Rearm;
                    Write(config, fourSamples | RisingIRQ);
                    bounce.Enabled = true;
                    gpio.OnGPIO(pin, true);
                    RunFor(4_000);
                    bounce.LimitReached -= Rearm;
                    if(gated)
                    {
                        Expect((Read(GPIOClock) & 1) == 0, "the bounce closed the GPIO clock gate");
                        RunFor(5_000);
                        Write(GPIOClock, filterClock);
                    }
                    Expect((Read(GPIOABase + Input) & bit) == 0 && (Read(GPIOABase + PinFlags) & bit) == 0 && !gpio.IRQ.IsSet,
                        $"the queued GPIO expiry cannot qualify the replacement edge (gated={gated})");
                    RunFor(3_999);
                    Expect((Read(GPIOABase + Input) & bit) == 0 && !gpio.IRQ.IsSet, "the replacement needs four active samples");
                    RunFor(1);
                    Expect((Read(GPIOABase + Input) & bit) != 0 && (Read(GPIOABase + PinFlags) & bit) != 0 && gpio.IRQ.IsSet,
                        "the replacement rising edge qualifies at its own deadline");
                    Write(config, 0);
                    Write(GPIOABase + PinFlags, bit);
                    gpio.OnGPIO(pin, false);
                }

                // Disabling DFE must not leave a stale high sample in the unfiltered input.
                bounce.LimitReached += () => Write(config, 0);
                Write(config, fourSamples | RisingIRQ);
                bounce.Enabled = true;
                gpio.OnGPIO(pin, true);
                RunFor(4_000);
                gpio.OnGPIO(pin, false);
                Expect(Read(config) == 0 && (Read(GPIOABase + Input) & bit) == 0,
                    "disabling the filter at expiry returns PDIR to live pin readback");
                gpio.ReleaseExternalInput(pin);
                Write(0x40012000 + pin * 4, 0);
            }

            public void CheckGPIOFilterPLL()
            {
                const ulong clockStatus = 0x4007c008, pllControl = 0x4007c020;
                const int padPin = 2;
                const ulong portB = GPIOABase + 0x100, pinConfig = portB + 0x80 + padPin * 4;
                const uint pin = 1u << padPin, pllLocked = 1u << 5;
                const uint pllDividedByEight = 0x70501, twelveSamples = 0x0b010000;
                var gpio = GPIOPort(1);

                Write(pllControl, 0x000f0611); // FIRC 96 MHz * 16 / (2 * 7), with FIRC still driving the system.
                RunFor(373_334);
                Expect((Read(clockStatus) & (pllLocked | 3u)) == pllLocked, "the auxiliary PLL locks without changing the system source");
                Write(GPIOClock, pllDividedByEight);
                gpio.OnGPIO(padPin, false);
                SelectGPIO(1, padPin);
                Write(pinConfig, twelveSamples | RisingIRQ);
                gpio.OnGPIO(padPin, true);
                RunFor(874);
                CheckInput(false, false, "the rising edge is unqualified after 874 ns");
                RunFor(1);
                CheckInput(true, true, "twelve samples qualify the rising edge at 875 ns");

                Write(portB + PinFlags, pin);
                Write(pinConfig, twelveSamples | FallingIRQ);
                gpio.OnGPIO(padPin, false);
                RunFor(371);
                Write(GPIOClock, pllDividedByEight & ~1u);
                RunFor(5_000);
                CheckInput(true, false, "closing the gate suspends the pending falling edge");
                Write(GPIOClock, pllDividedByEight);
                RunFor(503);
                CheckInput(true, false, "the falling edge is unqualified after 874 ns of active clock");
                RunFor(1);
                CheckInput(false, true, "the resumed filter keeps its phase and qualifies after 875 ns of active clock");

                void CheckInput(bool high, bool pending, string description)
                {
                    Expect(((Read(portB + Input) & pin) != 0) == high
                        && ((Read(portB + PinFlags) & pin) != 0) == pending && gpio.IRQ.IsSet == pending, description);
                }
            }

            public void CheckDMAGuestGateFault(ulong requestEnable = RequestEnable)
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const ulong faultStatus = 0xe000ed28;
                const uint unread = 0xa5;
                var cpu = (CortexM)machine["sysbus.cpu"];
                Write(DMAClockGate, 0);
                Expect(Read(DMAClockGate) == 0 && Read(requestEnable) == 0, "IPC8 is closed and DMA.REQEN starts at zero");
                Write(vectors, 0x20003000);
                Write(vectors + 4, entry | 1);
                Write(vectors + 12, handler | 1);
                Write(results, 0);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={requestEnable}
ldr r2, ={results}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #1
str.n r1, [r0]
ldr r3, ={DMAClockGate}
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #8]
movs r1, #1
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
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(1_000_000);

                Expect(Read(results) == 2, $"the closed-gate DMA load and store each fault, observed {Read(results)} faults");
                CheckFault(results + 16, "load");
                CheckFault(results + 32, "store");
                Expect(Read(results + 4) == unread, "the faulting load leaves its destination register unchanged");
                Expect(Read(results + 8) == 0, "the faulting store leaves DMA.REQEN at zero");
                Expect(Read(DMAClockGate) == 1 && Read(results + 12) == 1 && Read(RequestEnable) == 1,
                    "the guest can write and read DMA.REQEN after opening IPC8");

                void CheckFault(ulong record, string operation)
                {
                    var ipsr = Read(record);
                    var cfsr = Read(record + 4);
                    var bfar = Read(record + 8);
                    Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == requestEnable,
                        $"the closed-gate DMA {operation} raises a precise HardFault at DMA.REQEN, " +
                        $"observed IPSR=0x{ipsr:x}, CFSR=0x{cfsr:x}, BFAR=0x{bfar:x}");
                }
            }

            public void CheckGPIOGuestGateFault()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const ulong output = 0x40011300, faultStatus = 0xe000ed28;
                const uint outputBit = 1u << 7;
                var cpu = (CortexM)machine["sysbus.cpu"];
                Write(GPIOClock, 0);
                Expect(Read(GPIOClock) == 0 && Read(output) == 0, "IPC17 is closed and GPIOD.PDOR starts at zero");
                Write(vectors, 0x20003000);
                Write(vectors + 4, entry | 1);
                Write(vectors + 12, handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={output}
movs r1, #{outputBit}
str.n r1, [r0]
ldr r2, ={results}
ldr r3, ={GPIOClock}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{outputBit}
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

                var ipsr = Read(results);
                var cfsr = Read(results + 4);
                var bfar = Read(results + 8);
                var beforeReopenedWrite = Read(results + 12);
                var afterReopenedWrite = Read(results + 16);
                Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == output,
                    $"the closed-gate store raises a precise HardFault at GPIOD.PDOR, observed IPSR=0x{ipsr:x}, " +
                    $"CFSR=0x{cfsr:x}, BFAR=0x{bfar:x}, PDOR after reopening=0x{beforeReopenedWrite:x}, " +
                    $"PDOR after second store=0x{afterReopenedWrite:x}, PC=0x{cpu.PC.RawValue:x}");
                Expect(beforeReopenedWrite == 0, "the faulting store leaves GPIOD.PDOR at zero");
                Expect(Read(GPIOClock) == 1 && afterReopenedWrite == outputBit,
                    "the same store succeeds after opening IPC17 and the guest reads back GPIOD.PDOR");
            }

            public void CheckGPIOStoreMultipleToggle()
            {
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000800;
                const uint output = (uint)GPIOABase, toggle = output + 0x0c, direction = output + 0x14;
                const int outputPin = Pin + 1;
                const uint outputBit = 1u << outputPin, filterEnable = 1u << 16;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var gpio = GPIOPort(0);
                Write(GPIOClock, 1);
                SelectGPIO(0, outputPin);
                Write(direction, outputBit);
                // The other pin's filter enables the timed access path for the GPIO port.
                Write(GPIOABase + PinConfig, filterEnable);
                Write(toggle, outputBit);
                Expect(Read(output) == outputBit && gpio.IsDrivingHigh(outputPin),
                    "scalar PTOR write drives the selected output high");
                Write(toggle, outputBit);
                Expect(Read(output) == 0 && !gpio.IsDrivingHigh(outputPin),
                    "second scalar PTOR write restores the low output");

                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                Write(observations, Untouched);
                Write(observations + 4, Untouched);
                cpu.AssembleBlock(code, $@"
ldr r0, ={toggle}
movs r1, #{outputBit}
movs r2, #0
mov r3, r1
stmia.w r0!, {{r1-r3}}
ldr r4, ={observations}
str r0, [r4]
ldr r0, ={output}
ldr r1, [r0]
str r1, [r4, #4]
wfi
b .");
                cpu.VectorTableOffset = vectors;
                cpu.IsHalted = false;
                try
                {
                    RunFor(10_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Expect(Read(observations) == toggle + 12, "guest STMIA completes all three beats and writes back the base");
                var observed = Read(observations + 4);
                Expect(observed == outputBit, $"guest STMIA toggles GPIOA PTOR once, observed PDOR 0x{observed:x}");
                Expect(Read(output) == outputBit && Read(direction) == outputBit && gpio.IsDrivingHigh(outputPin),
                    "guest PTOR and PDDR writes leave the routed output high");
            }

            public void CheckGPIOFilterFromCPU()
            {
                const uint pad = 0x40012000 + Pin * 4;
                Write(pad, 0x102); // GPIO, pull-down.
                CheckGuestFilterWrite(pad, 0x103);

                machine.Reset();
                Write(pad, 0x100);
                Write(GPIOABase + 0x14, PinBit); // Enable the output with the low reset value in PDOR.
                CheckGuestFilterWrite((uint)GPIOABase, PinBit);
            }

            private void CheckGuestFilterWrite(uint target, uint value)
            {
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20002000;
                const uint port = (uint)GPIOABase;
                var cpu = (CortexM)machine["sysbus.cpu"];
                Write(GPIOClock, 0xb0201); // SIRC divided by 12 gives a 1 MHz filter clock.
                Write(GPIOABase + PinConfig, 0x3010000 | RisingIRQ);
                cpu.PerformanceInMips = 100;
                cpu.AssembleBlock(code, $@"
ldr r0, ={target}
ldr r1, ={port}
ldr r2, ={observations}
movw r3, #{value}
.rept 230
nop
.endr
str r3, [r0]
ldr r4, [r1, #0x10]
str r4, [r2]
.rept 385
nop
.endr
ldr r4, [r1, #0x10]
str r4, [r2, #4]
.rept 65
nop
.endr
ldr r4, [r1, #0x10]
str r4, [r2, #8]
ldr r4, [r1, #0x1c]
str r4, [r2, #12]
b .
");
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                for(var sample = 0u; sample < 4; sample++)
                {
                    Write(observations + 4 * sample, uint.MaxValue);
                }
                cpu.VectorTableOffset = vectors;

                var gpio = (YuntuGPIO)machine["sysbus.gpioa"];
                ulong? start = null, firstIRQ = null;
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordIRQ(bool asserted)
                {
                    if(asserted)
                    {
                        firstIRQ ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.AddHook(code, RecordStart);
                gpio.IRQ.AddStateChangedHook(RecordIRQ);
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    gpio.IRQ.RemoveStateChangedHook(RecordIRQ);
                    cpu.RemoveHook(code, RecordStart);
                }
                var irqDelay = firstIRQ - start;
                Expect(irqDelay is >= 6340 and <= 6350,
                    $"guest write to 0x{target:x} raises IRQ 4000 ns after the store, got {irqDelay} ns from entry");
                Expect(Read(observations) == 0, $"guest write to 0x{target:x} keeps PDIR low immediately");
                Expect(Read(observations + 4) == 0, $"guest write to 0x{target:x} keeps PDIR low before four microseconds of samples");
                Expect(Read(observations + 8) == PinBit && Read(observations + 12) == PinBit,
                    $"guest PDIR and PIFR reflect four samples after the write to 0x{target:x}");
            }

            private void CheckGPIOPadInputs(YuntuGPIO gpio, uint filter)
            {
                const int externalPin = 9, pulledPin = 10;
                const uint externalBit = 1u << externalPin, pulledBit = 1u << pulledPin;
                const ulong pctrl = 0x40012000, gpioPCR = 0x40011080;
                const uint digitalGPIO = 0x100, pullDown = 2, pullUp = 3, invert = 1 << 4;

                Write(gpioPCR + externalPin * 4, RisingIRQ);
                gpio.OnGPIO(externalPin, true);
                Expect((Read(GPIOABase + Input) & externalBit) == 0 && !gpio.IRQ.IsSet,
                    "ALT0 disables the digital GPIO input and rising-edge IRQ");
                Write(gpioPCR + externalPin * 4, invert);
                Expect((Read(GPIOABase + Input) & externalBit) == 0, "ALT0 reads zero even with INVE enabled");
                Write(gpioPCR + externalPin * 4, 0);

                Write(pctrl + pulledPin * 4, pullUp);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0, "pull settings do not change the analog pin readback");
                Write(pctrl + pulledPin * 4, digitalGPIO | pullDown);
                Write(gpioPCR + pulledPin * 4, filter | RisingIRQ);
                Write(pctrl + pulledPin * 4, digitalGPIO | pullUp);
                RunFor(3999);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0 && !gpio.IRQ.IsSet,
                    "changing the pull waits for four stable samples");
                RunFor(1);
                Expect((Read(GPIOABase + Input) & pulledBit) == pulledBit && gpio.IRQ.IsSet,
                    "pull-up passes through the digital filter and raises the GPIO IRQ");

                Write(pctrl + pulledPin * 4, pullUp);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0, "ALT0 masks the previously qualified filter level immediately");
                Write(gpioPCR + pulledPin * 4, 0);
                Write(GPIOABase + PinFlags, pulledBit);
                Write(pctrl + pulledPin * 4, digitalGPIO | pullUp);
                Write(GPIOABase + 0x14, pulledBit);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0, "a driven GPIO low overrides the pull-up");
                Write(GPIOABase + 0x14, 0);
                Expect((Read(GPIOABase + Input) & pulledBit) == pulledBit, "releasing the output exposes the pull-up again");
                gpio.OnGPIO(pulledPin, false);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0, "an external low overrides the pull-up");
                Write(pctrl + pulledPin * 4, digitalGPIO | pullDown);
                gpio.OnGPIO(pulledPin, true);
                Expect((Read(GPIOABase + Input) & pulledBit) == pulledBit, "an external high overrides the pull-down");
                gpio.ReleaseExternalInput(pulledPin);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0, "releasing an external high restores the pull-down");

                Write(pctrl + pulledPin * 4, digitalGPIO | pullUp);
                gpio.OnGPIO(pulledPin, false);
                Write(gpioPCR + pulledPin * 4, filter | RisingIRQ);
                gpio.ReleaseExternalInput(pulledPin);
                RunFor(3999);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0 && !gpio.IRQ.IsSet,
                    "releasing an external low starts the pull-up qualification");
                RunFor(1);
                Expect((Read(GPIOABase + Input) & pulledBit) == pulledBit && gpio.IRQ.IsSet,
                    "the qualified pull-up is visible in PDIR and raises the GPIO IRQ");
                Write(gpioPCR + pulledPin * 4, 0);
                Write(GPIOABase + PinFlags, pulledBit);
                Write(pctrl + pulledPin * 4, 0);
                Expect((Read(GPIOABase + Input) & pulledBit) == 0, "remuxing to ALT0 immediately disables digital reads");
            }

            private void CheckGPIOPadOutput(YuntuGPIO gpio)
            {
                const int pin = 12;
                const uint bit = 1u << pin, pwm = 2;
                const ulong pad = 0x40012000 + pin * 4, output = GPIOABase, direction = GPIOABase + 0x14;
                const ulong timer = 0x4004a000;
                Write(output, bit);
                Write(direction, bit);
                Expect(Read(output) == bit && !gpio.IsDrivingHigh(pin), "ALT0 keeps the output latch disconnected from the pad");

                SelectGPIO(0, pin);
                Expect(gpio.IsDrivingHigh(pin), "ALT1 drives the previously latched GPIO high");
                Write(0x4007d128, 1); // eTMR1 uses the fast bus clock.
                Write(timer + 0x34, 39);
                Write(timer + 0x200, 1);
                Write(timer + 0x208, 20);
                Write(timer + 0x10, 0x2f01); // PWM channel 6 starts high.
                var driveChanges = 0;
                void CountDriveChanges(uint _) => driveChanges++;
                gpio.OutputsChanged += CountDriveChanges;
                try
                {
                    Write(pad, pwm << 8);
                    Expect(driveChanges == 0 && gpio.IsDrivingHigh(pin), "remuxing between two high sources preserves the pad level");
                    Write(output, 0);
                    Expect(driveChanges == 0 && gpio.IsDrivingHigh(pin), "PDOR writes under ALT2 affect only the GPIO latch");
                    SelectGPIO(0, pin);
                    Expect(driveChanges == 1 && !gpio.IsDrivingHigh(pin), "returning to ALT1 drives the updated latch once");
                    Write(output, bit);
                    Write(timer + 0x28, 0x20000040); // Release the masked channel 6 output.
                    Write(pad, pwm << 8);
                    Expect(driveChanges == 3 && !gpio.IsDrivingHigh(pin), "a released ALT2 pad stays disconnected from the GPIO latch");
                    gpio.OnGPIO(pin, false);
                    Expect((Read(GPIOABase + Input) & bit) == 0, "the released ALT2 pad reads its external level");
                }
                finally
                {
                    gpio.OutputsChanged -= CountDriveChanges;
                }
                Write(pad, 0);
                Write(timer + 0x10, 0);
                Write(output, 0);
                Write(direction, 0);
            }

            private void CheckGPIOFractionalFilter(YuntuGPIO gpio)
            {
                const uint sircDividedBySeven = 0x60201, sircDividedByFive = 0x40201;
                const uint twelveSamples = 0x0b010000;
                Write(GPIOABase + PinFlags, PinBit);
                Write(GPIOABase + PinConfig, 0);
                Write(GPIOClock, sircDividedBySeven);
                Write(GPIOABase + PinConfig, twelveSamples | RisingIRQ);
                gpio.OnGPIO(Pin, true);
                RunFor(2_501);
                Write(GPIOClock, sircDividedBySeven & ~1u);
                RunFor(20_000);
                Expect(!gpio.IRQ.IsSet && Read(GPIOABase + Input) == 0, "closing the GPIO gate holds the partial source cycle");
                Write(GPIOClock, sircDividedBySeven);
                RunFor(4_498);
                Expect(!gpio.IRQ.IsSet && Read(GPIOABase + Input) == 0, "no GPIO change before twelve divided clock cycles");
                RunFor(1);
                Expect(gpio.IRQ.IsSet && Read(GPIOABase + Input) == PinBit, "twelve SIRC/7 cycles qualify at 7000 ns of active time");

                Write(GPIOABase + PinFlags, PinBit);
                Write(GPIOABase + PinConfig, twelveSamples | FallingIRQ);
                gpio.OnGPIO(Pin, false);
                RunFor(1_800);
                Write(GPIOClock, sircDividedByFive);
                RunFor(3_749);
                Expect(!gpio.IRQ.IsSet && Read(GPIOABase + Input) == PinBit, "partial divided cycle restarts after a divider write");
                RunFor(1);
                Expect(gpio.IRQ.IsSet && Read(GPIOABase + Input) == 0, "three elapsed filter cycles survive the divider change");
            }

            private void CheckGPIOFilterSourceSwitch()
            {
                const int padPin = 2;
                const ulong port = GPIOABase + 0x100, mux = 0x40013008, config = port + 0x88;
                const uint pin = 1u << padPin, etmr1 = 2u << 8, divideBySeven = 6u << 16;
                const uint sirc = divideBySeven | 0x201, firc = divideBySeven | 0x101;
                const uint width = 3u << 24, enableFilter = 1u << 16;
                var gpio = GPIOPort(1);
                Write(mux, etmr1);
                foreach(var gate in new[] { false, true })
                {
                    Write(GPIOClock, sirc);
                    Write(config, width);
                    Write(config, width | enableFilter | RisingIRQ);
                    gpio.OnGPIO(padPin, true);
                    RunFor(101);
                    if(gate)
                    {
                        Write(GPIOClock, sirc & ~1u);
                        Write(GPIOClock, firc & ~1u);
                        RunFor(10_000);
                        Expect((Read(port + Input) & pin) == 0 && !gpio.IRQ.IsSet,
                            "changing the source while gated does not qualify the alternate pin");
                    }

                    Write(GPIOClock, firc);
                    // Four samples require 28 source cycles. The 26.788 remaining cycles take 279.042 ns at 96 MHz.
                    RunFor(279);
                    Expect((Read(port + Input) & pin) == 0 && !gpio.IRQ.IsSet,
                        "the alternate pin remains unqualified one nanosecond before the deadline");
                    RunFor(1);
                    Expect((Read(port + Input) & pin) == pin && (Read(port + PinFlags) & pin) == pin && gpio.IRQ.IsSet,
                        "the alternate pin updates PDIR and IRQ at the fractional deadline");

                    Write(config, 0);
                    gpio.OnGPIO(padPin, false);
                    Write(port + PinFlags, pin);
                }
                Write(mux, 0);
            }

            private void CheckGPIOSoftwareReset()
            {
                const uint clockEnable = 0x201, gpioPullup = 0x103;
                const ulong firstPad = 0x40012000 + Pin * 4;
                const ulong output = 0, outputEnable = 0x14, inputEnable = 0x18;
                const uint outputBit = PinBit << 1;
                Write(GPIOClock, clockEnable);
                for(var port = 0; port < 5; port++)
                {
                    var address = GPIOABase + (ulong)port * 0x100;
                    var gpio = GPIOPort(port);
                    gpio.OnGPIO(Pin, false);
                    Write(firstPad + (ulong)port * 0x1000, gpioPullup);
                    Write(address + PinFlags, uint.MaxValue);
                    Write(address + output, outputBit);
                    Write(address + outputEnable, outputBit);
                    Write(address + inputEnable, PinBit);
                    Write(address + PinConfig, RisingIRQ);
                    gpio.OnGPIO(Pin, true);
                    Expect(gpio.IRQ.IsSet && Read(address + PinFlags) == PinBit, $"GPIO port {port} IRQ armed before reset");
                }

                Write(GPIOClock, clockEnable | 2);
                for(var port = 0; port < 5; port++)
                {
                    var address = GPIOABase + (ulong)port * 0x100;
                    var gpio = GPIOPort(port);
                    Expect(Read(address + PinConfig) == 0 && Read(address + PinFlags) == 0 && !gpio.IRQ.IsSet,
                        $"GPIO port {port} IPC reset clears PCR, PIFR and IRQ");
                    Expect(Read(address + output) == 0 && Read(address + outputEnable) == 0 && Read(address + inputEnable) == uint.MaxValue,
                        $"GPIO port {port} IPC reset restores data and enables");
                    Expect(Read(firstPad + (ulong)port * 0x1000) == gpioPullup && Read(address + Input) == PinBit,
                        $"GPIO port {port} IPC reset preserves PCTRL and external level");
                    Write(address + output, outputBit);
                    Write(address + PinConfig, RisingIRQ);
                    Expect(Read(address + output) == 0 && Read(address + PinConfig) == 0, $"GPIO port {port} writes are held in reset");
                }

                Write(GPIOClock, clockEnable);
                var gpioA = GPIOPort(0);
                Expect(!gpioA.IRQ.IsSet && Read(GPIOABase + PinFlags) == 0, "releasing GPIO reset does not restore the old interrupt");
                Write(GPIOABase + PinConfig, RisingIRQ);
                gpioA.OnGPIO(Pin, false);
                gpioA.OnGPIO(Pin, true);
                Expect(gpioA.IRQ.IsSet && Read(GPIOABase + PinFlags) == PinBit, "GPIO can signal a fresh edge after reset");
            }

            private void CheckGPIOPowerDown()
            {
                const int dmaPin = Pin + 1, outputPin = Pin + 2;
                const uint outputBit = 1u << outputPin;
                var gpio = GPIOPort(0);
                var gpioe = GPIOPort(4);
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
                SelectGPIO(0, dmaPin);
                SelectGPIO(0, outputPin);
                Write(GPIOABase + PinConfig + 4, RisingEdge);
                Write(GPIOABase, outputBit);
                Write(GPIOABase + 0x14, outputBit);
                StartTransfer(GPIOABase + Input, GPIORequestBase, count: 1);
                wku.WriteByte(4, 0x11);
                gpioe.OnGPIO(3, false);
                Expect(gpio.IRQ.IsSet && gpio.IsDrivingHigh(outputPin), "GPIO IRQ and pad are high before PowerDown");

                pcu.WriteDoubleWord(0xc, 1);
                pcu.OnGPIO(0, true);
                Expect(pcu.IsPowerDown && !gpio.IRQ.IsSet, "PowerDown masks the GPIO interrupt output");
                gpio.OnGPIO(dmaPin, true);
                Write(GPIOABase, 0);
                Expect(gpio.IsExternalHigh(dmaPin) && gpio.IsDrivingHigh(outputPin), "PowerDown keeps the external input and last driven GPIO level");
                Expect((Read(GPIOABase + PinFlags) & (1u << dmaPin)) == 0 && Read(RequestStatus) == 0
                    && Read(Destination) == Untouched, "a GPIO edge in PowerDown neither sets PIFR nor queues DMA");

                gpioe.OnGPIO(3, true);
                RunFor(20_000);
                Expect(!pcu.IsPowerDown && rcu.WasPowerDownWake && wku.ReadDoubleWord(0x20) == 0x10,
                    "the physical PE3 input still reaches WKU4 and wakes through reset");
                Expect(!gpio.IsDrivingHigh(outputPin) && !gpio.IRQ.IsSet && Read(GPIOABase + PinFlags) == 0,
                    "GPIO output and interrupt state return to default after wake reset");
                SelectGPIO(0, Pin);
                Write(GPIOABase + PinConfig, RisingIRQ);
                gpio.OnGPIO(Pin, false);
                gpio.OnGPIO(Pin, true);
                Expect(gpio.IRQ.IsSet, "GPIO detects a new edge again after wake reset");
            }

            public void CheckAlwaysOn()
            {
                Write(DMAClockGate, 1);
                const uint source = 0x20000400, firstValue = 0x13579bdf, secondValue = 0x2468ace0;
                const ulong softwareStart = Control + 0x20;
                Write(source, firstValue);

                StartTransfer(source, 0, count: 1);
                dma.SetRequest(0, true);
                Expect(Read(Selector) == 0 && Read(RequestStatus) == 0 && Read(Destination) == Untouched,
                    "CHMUX=0 disconnects the hardware level even when REQEN is set");
                dma.SetRequest(0, false);
                dma.PulseRequest(0);
                Expect(Read(RequestEnable) == 1 && Read(RequestStatus) == 0 && Read(Destination) == Untouched,
                    "CHMUX=0 cannot latch a hardware pulse");
                Write(softwareStart, 1);
                Expect(Read(Destination) == firstValue && Read(Done) == 1 && DMACompletionIRQ,
                    "software START still runs the channel with its hardware input disconnected");

                Write(Control, Pause);
                StartTransfer(source, 62);
                Expect(Read(RequestStatus) == 1 && Read(Destination) == Untouched,
                    "Source 62 stays asserted during pause without transferring");
                Write(Control, 0);
                Expect(Read(Destination) == firstValue && Read(Destination + 4) == firstValue && DMACompletionIRQ &&
                    Read(RequestEnable) == 0 && Read(RequestStatus) == 1,
                    "Source 62 completes the block after resuming and remains asserted");

                Write(source, secondValue);
                StartTransfer(source, 63);
                Expect(Read(Destination) == secondValue && Read(Destination + 4) == secondValue && DMACompletionIRQ &&
                    Read(RequestEnable) == 0 && Read(Done) == 1,
                    "Source 63 completes both iterations and disables the request");

                Write(Control, DebugDisable);
                StartTransfer(source, 63, count: 1);
                Expect(Read(Destination) == Untouched && Read(RequestStatus) == 1 && !DMACompletionIRQ,
                    "Debug halt holds the continuous request pending with DBGDIS set");
                ((CortexM)machine["sysbus.cpu"]).IsHalted = false;
                Expect(Read(Destination) == secondValue && DMACompletionIRQ, "Debug resume services the continuous request");
            }

            private void CheckGPIOPort(int port, uint mode)
            {
                var gpio = GPIOPort(port);
                var address = GPIOABase + (ulong)port * 0x100;
                var request = GPIORequestBase + (uint)port;
                var name = "ABCDE"[port];
                var firstLevel = mode != FallingEdge;
                var description = $"GPIO{name} request selector {request}";
                SelectGPIO(port, Pin);
                gpio.OnGPIO(Pin, !firstLevel);
                StartTransfer(address + Input, request);
                Write(address + PinConfig, mode);

                gpio.OnGPIO(Pin, firstLevel);
                var firstValue = firstLevel ? PinBit : 0;
                Expect(Read(Destination) == firstValue && Read(Destination + 4) == Untouched && (Read(Complete) & 1) == 0,
                    $"{description} first qualifying edge transfers one word");
                gpio.OnGPIO(Pin, !firstLevel);
                if(mode != BothEdges)
                {
                    Expect(Read(Destination + 4) == Untouched, $"{description} ignores the opposite edge");
                    gpio.OnGPIO(Pin, firstLevel);
                }
                var secondLevel = mode == BothEdges ? !firstLevel : firstLevel;
                var secondValue = secondLevel ? PinBit : 0;
                Expect(Read(Destination + 4) == secondValue && (Read(Complete) & 1) != 0 &&
                    (Read(Done) & 1) != 0 && DMACompletionIRQ, $"{description} second qualifying edge completes the block");
                Expect(Read(address + PinFlags) == PinBit && !gpio.IRQ.IsSet, $"{description} sets PIFR without GPIO IRQ");
                Write(address + PinFlags, PinBit);
                Expect(Read(address + PinFlags) == 0, $"{description} W1C clears PIFR");
                Write(address + PinConfig, 0);
            }

            private void StartTransfer(ulong source, uint selector, uint count = 2)
            {
                Write(RequestEnable, 0);
                Write(Complete, 1);
                Write(Done, 1);
                Write(Selector, selector);
                Write(Descriptor, (uint)source);
                Write(Descriptor + 4, 0x02020000); // 32-bit source and destination widths.
                Write(Descriptor + 8, 4);
                Write(Descriptor + 0x10, Destination);
                Write(Descriptor + 0x14, (count << 16) | 4);
                Write(Descriptor + 0x1c, (count << 16) | 0x8008);
                for(var word = 0u; word < count; word++)
                {
                    Write(Destination + 4 * word, Untouched);
                }
                Write(RequestEnable, 1);
            }

            private YuntuGPIO GPIOPort(int index) => (YuntuGPIO)machine["sysbus.gpio" + "abcde"[index]];

            private void SelectGPIO(int port, int pin) => Write(0x40012000 + (ulong)port * 0x1000 + (ulong)pin * 4, 0x100);
            private bool DMACompletionIRQ => dma.Connections[0].IsSet;
            private uint Read(ulong address) => bus.ReadDoubleWord(address);
            private void Write(ulong address, uint value) => bus.WriteDoubleWord(address, value);

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException(description);
                }
            }

            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private const ulong Control = 0x40008000, Complete = Control + 4, RequestEnable = Control + 0x18;
            private const ulong DMAClockGate = 0x4007d020;
            private const ulong RequestStatus = Control + 0x1c, Done = Control + 0x24, Selector = Control + 0x40;
            private const ulong Descriptor = Control + 0x400, GPIOABase = 0x40011000, GPIOClock = 0x4007d044;
            private const ulong Input = 0x10, PinFlags = 0x1c, PinConfig = 0x80 + Pin * 4;
            private const int Pin = 5;
            private const uint PinBit = 1u << Pin, GPIORequestBase = 49, Destination = 0x20000500, Untouched = 0xaaaaaaaa;
            private const uint RisingEdge = 1, FallingEdge = 2, BothEdges = 3, RisingIRQ = 9, FallingIRQ = 10;
            private const uint Pause = 1u << 17, DebugDisable = 1u << 2;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuDMA dma;
        }
    }
}
