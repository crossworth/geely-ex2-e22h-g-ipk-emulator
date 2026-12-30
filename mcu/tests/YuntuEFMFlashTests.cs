using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode
{
    public static class YuntuEFMFlashTests
    {
        public static void CheckYuntuEFMBlankPFlash(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBlankPFlash(), "EFM controls guest stores before loading a PFlash image");

        public static void CheckYuntuPFlashProgramming(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPFlashProgramming(), "EFM PFlash command and execution checks passed");

        public static void CheckYuntuEFMOperationClock(this IMachine machine)
            => Check(machine, fixture => fixture.CheckOperationClock(), "EFM command clock and remaining ticks verified");

        public static void CheckYuntuOriginalFlashStartup(this IMachine machine, bool bankB)
            => Check(machine, fixture => fixture.CheckOriginalFlashStartup(Scheduler(bankB)),
                "Original startup configures EFM before enabling IPC16 and reaches FreeRTOS");

        public static void CheckYuntuEFMGuestPrescalerAndReset(this IMachine machine, bool lowVoltage)
            => Check(machine, fixture => fixture.CheckGuestPrescalerAndReset(lowVoltage),
                "EFM retimes a pending program and discards it on power loss");

        public static void CheckYuntuEFMDeepSleep(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDeepSleep(), "EFM DeepSleep power and flash wake verified");

        public static void CheckYuntuEFMBootSwapLowPowerWake(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBootSwapLowPowerWake(),
                "EFM pending swap survives DeepSleep and activates on PowerDown wake reset");

        public static void CheckYuntuEFMECC(this IMachine machine)
            => Check(machine, fixture => fixture.CheckECC(), "EFM ECC status and IRQ21 verified");

        public static void CheckYuntuEFMCommandSequence(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCommandSequence(), "EFM adjacent command writes verified");

        public static void CheckYuntuEFMProtection(this IMachine machine)
            => Check(machine, fixture => fixture.CheckProtection(), "EFM protection at command launch verified");

        public static void CheckYuntuEFMNVRProtection(this IMachine machine)
            => Check(machine, fixture => fixture.CheckNVRProtection(), "EFM CUS_NVR protection verified");

        public static void CheckYuntuDFlashProgramming(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDFlashProgramming(), "EFM DFlash erased phrase verified");

        public static void CheckYuntuDFlashGuestDeadline(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDFlashGuestDeadline(), "EFM guest programming deadline verified");

        public static void CheckYuntuPFlashGuestDeadline(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPFlashGuestDeadline(), "EFM guest programming deadline verified");

        public static void CheckYuntuPFlashGuestBusyWrite(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestBusyAccess(programFlash: true, read: false),
                "EFM rejects a guest PFlash store one instruction before DONE");

        public static void CheckYuntuDFlashGuestBusyWrite(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestBusyAccess(programFlash: false, read: false),
                "EFM rejects a guest DFlash store one instruction before DONE");

        public static void CheckYuntuEFMGuestStagingOverflow(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestStaging(StagingCase.Overflow),
                "EFM rejects the extra STMIA word without replaying the staged DFlash phrase");

        public static void CheckYuntuEFMGuestWatchedPhrase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestStaging(StagingCase.Watched),
                "EFM stages both STMIA words exactly once with a watchpoint on the second word");

        public static void CheckYuntuEFMGuestInterruptedPhrase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestStaging(StagingCase.Interrupted),
                "An interrupt handler can write to DFlash while a watched STMIA is suspended");

        private enum StagingCase
        {
            Overflow,
            Watched,
            Interrupted
        }

        public static void CheckYuntuPFlashGuestBusyRead(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestBusyAccess(programFlash: true, read: true),
                "EFM faults a guest PFlash load one instruction before DONE and retries it after completion");

        public static void CheckYuntuDFlashGuestBusyRead(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestBusyAccess(programFlash: false, read: true),
                "EFM faults a guest DFlash load one instruction before DONE and retries it after completion");

        public static void CheckYuntuEFMGuestLaunchTimestamp(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestLaunchTimestamp(),
                "EFM PFlash and DFlash deadlines follow the guest CMD store");

        public static void CheckYuntuEFMGuestDoneAcknowledgement(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestDoneAcknowledgement(),
                "EFM DONE acknowledgement follows the guest STS store");

        public static void CheckYuntuFlashReload(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFlashReload(TemporaryProfile()), "EFM busy profile reload verified");

        public static void CheckYuntuEFMProgramProfile(this IMachine machine)
            => Check(machine, fixture => fixture.CheckProgramProfile(TemporaryProfile()),
                "EFM persistent PFlash profile selection and reload verified");

        public static void CheckYuntuPFlashReloadKeepsBootSwap(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPFlashReloadKeepsBootSwap(TemporaryProfile()),
                "EFM PFlash reload preserves the committed bank selection for reset");

        public static void CheckYuntuPFlashInstructionCollision(this IMachine machine)
            => Check(machine, fixture => fixture.CheckInstructionCollision(0xfd000, 0xfc000),
                "Instruction BusFault and bank recovery verified");

        public static void CheckYuntuPFlashVectorCollision(this IMachine machine)
            => Check(machine, fixture => fixture.CheckVectorCollision(),
                "Busy PFlash rejects both SVC and HardFault vector reads");

        public static void CheckYuntuDFlashInstructionCollision(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckInstructionCollision(0x13f800, 0x13fc00);
                Console.WriteLine("Instruction BusFault and bank recovery verified");
                fixture.CheckDFlashRewrite();
            }, "Rewritten DFlash instructions executed");

        public static void CheckYuntuPFlashDataCollision(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDataCollision(0xfc000, 0xfc300),
                "Data BusFault, DMA source error and independent bank verified");

        public static void CheckYuntuDFlashDataCollision(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDataCollision(0x13fc00, 0x13ff00),
                "Data BusFault, DMA source error and independent bank verified");

        public static void CheckYuntuPFlashLaunchCollision(this IMachine machine)
            => Check(machine, fixture => fixture.CheckLaunchCollision(0xfd000, 0xfc000),
                "Launch completed before the following fetch fault");

        public static void CheckYuntuDFlashLaunchCollision(this IMachine machine)
            => Check(machine, fixture => fixture.CheckLaunchCollision(0x13f800, 0x13fc00),
                "Launch completed before the following fetch fault");

        public static void CheckYuntuPFlashBankSwap(this IMachine machine, bool startsInBankB)
            => Check(machine, fixture => fixture.CheckBankSwap(startsInBankB),
                "EFM bank switch on guest reset and DFlash persistence verified");

        public static void CheckYuntuBootNVRErase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBootNVRErase(),
                "EFM Boot NVR erase selected the original bank A scheduler");

        public static void CheckYuntuEFMGuestSwapProfile(this IMachine machine, bool startsInBankB, string directory)
            => Check(machine, fixture => fixture.CheckGuestSwapProfile(startsInBankB, directory),
                "EFM guest reset persisted the selected bank and both flash images");

        public static void CheckYuntuEFMBootEraseProfile(this IMachine machine, string directory)
            => Check(machine, fixture => fixture.CheckBootEraseProfile(directory),
                "EFM Boot NVR erase persisted bank A and preserved both flash images");

        public static void CheckYuntuInterruptedPFlashProgram(this IMachine machine, bool startsInBankB)
            => Check(machine, fixture => fixture.InterruptPFlashProgram(startsInBankB),
                "Inactive PFlash program still busy at shutdown");

        public static void CheckYuntuInterruptedBootSwap(this IMachine machine, bool startsInBankB)
            => Check(machine, fixture => fixture.RetryPFlashAndInterruptSwap(startsInBankB),
                "Boot swap still busy at shutdown");

        public static void CheckYuntuRecoveredBootSwap(this IMachine machine, bool startsInBankB)
            => Check(machine, fixture => fixture.RetryBootSwap(startsInBankB),
                "Retried boot swap reached the original alternate bank scheduler");

        public static void CheckYuntuRecoveredProfile(this IMachine machine, bool bankB)
            => Check(machine, fixture => fixture.CheckUpdateBank(bankB, updatedBankActive: true),
                "Reopened profile booted the original alternate bank");

        public static void CheckYuntuEFMInterruptProgram(this IMachine machine, bool startsInBankB, string directory)
            => CheckRecovery(machine, startsInBankB, directory, RecoveryStep.InterruptProgram);

        public static void CheckYuntuEFMInterruptSwap(this IMachine machine, bool startsInBankB, string directory)
            => CheckRecovery(machine, startsInBankB, directory, RecoveryStep.InterruptSwap);

        public static void CheckYuntuEFMRetrySwap(this IMachine machine, bool startsInBankB, string directory)
            => CheckRecovery(machine, startsInBankB, directory, RecoveryStep.RetrySwap);

        public static void CheckYuntuEFMReopenSwap(this IMachine machine, bool startsInBankB, string directory)
            => CheckRecovery(machine, startsInBankB, directory, RecoveryStep.ReopenSwap);

        private static void CheckRecovery(IMachine machine, bool startsInBankB, string directory, RecoveryStep step)
            => Check(machine, fixture => fixture.CheckRecovery(startsInBankB, directory, step),
                $"EFM recovery from bank {(startsInBankB ? "B" : "A")}: {step} verified");

        private enum RecoveryStep
        {
            InterruptProgram,
            InterruptSwap,
            RetrySwap,
            ReopenSwap
        }

        private static uint Scheduler(bool bankB) => bankB ? 0x51220u : 0x52484u;

        // Renode keeps the backing files until the EFM releases its open streams at machine disposal.
        private static string TemporaryProfile()
            => Directory.CreateDirectory(TemporaryFilesManager.Instance.GetUnusedFilePath()).FullName;

        private static void Check(IMachine machine, Action<FlashFixture> action, string marker)
        {
            Environment.ExitCode = 1;
            action(new FlashFixture(machine));
            Console.WriteLine(marker);
            Environment.ExitCode = 0;
        }

        private sealed class FlashFixture
        {
            public FlashFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                efm = (YuntuEFM)machine["sysbus.efm"];
                dma = (YuntuDMA)machine["sysbus.dma"];
            }

            public void CheckDeepSleep()
            {
                const uint flashCode = 0x100, flashFunction = 0x4770202a;
                const uint wakeIRQ = 1 << 17, deepPowerDownEnable = 1u << 31;
                const uint programmedWord = 0x12345678, resetControl = 0x00180300;
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                var image = CreateErasedPFlash();
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)flashCode), flashFunction);
                LoadSyntheticPFlash(image);
                PrepareCPU();
                const uint handler = Code + 0x80;
                Write(Vectors + (16 + 17) * sizeof(uint), handler | 1);
                cpu.AssembleBlock(handler, "bx lr");
                cpu.AssembleBlock(Code, $@"
start:
ldr r2, ={InstructionData}
wait_request:
ldr r1, [r2]
cmp r1, #0xff
beq wait_request
movs r3, #0xff
str r3, [r2]
ldr r0, =0xe000ed10
str r1, [r0]
wfi
ldr r1, ={flashCode | 1}
blx r1
ldr r1, ={Results}
str r0, [r1]
b start
");
                Write(NVICEnable, wakeIRQ);
                cpu.SP = Read(Vectors);
                cpu.PC = Code;

                cpu.IsHalted = false;
                try
                {
                    CheckSleep(deep: false, powerDownEnabled: true);
                    CheckSleep(deep: true, powerDownEnabled: false);
                    CheckWakeBeforeAcknowledgement();
                    CheckSleep(deep: true, powerDownEnabled: true);

                    RequestSleep(deep: true, powerDownEnabled: true);
                    RunUntilSleep();
                    Equal(0, Read(Results), "the core is asleep before the reset");
                    Equal(0, scu.FastBusFrequency != 0 ? 1u : 0u, "the MCU is in DeepSleep before the reset");
                    CheckPoweredDownFlash("DeepSleep", flashCode, PFlashUpper, DFlashStart);

                    machine.Reset();
                    cpu.IsHalted = true;
                    Equal(1, scu.FastBusFrequency != 0 ? 1u : 0u, "the MCU reset restores the active clocks");
                    Equal(resetControl, Read(Control), "reset clears DPD_EN and restores EFM control");
                    Equal(Idle, Read(Status), "reset restores the idle status and clears completion");
                    Equal(flashFunction, Read(flashCode), "reset makes the first PFlash bank readable again");
                    Equal(uint.MaxValue, Read(PFlashUpper), "reset makes the second PFlash bank readable again");
                    Equal(programmedWord, Read(DFlashStart), "reset makes the completed DFlash word readable again");
                    ProgramWord(DFlashStart + 8, 0x98765432);
                    CheckLatePowerDown(DFlashStart + 3 * FlashPhraseBytes, atDeadline: false);
                    CheckLatePowerDown(DFlashStart + 5 * FlashPhraseBytes, atDeadline: true);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                void CheckLatePowerDown(uint address, bool atDeadline)
                {
                    var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                    // Keep the nominal 2 MHz EFM clock independent of the core source during DeepSleep.
                    Write(Control, 0);
                    if(atDeadline)
                    {
                        InterruptProgramAtDeadline(address, EnterDeepSleep, programmedWord);
                    }
                    else
                    {
                        Write(address, programmedWord);
                        Write(address + 4, 0);
                        Launch(0x03);
                        RunFor(10);
                        EnterDeepSleep();
                        RunFor(34);
                        Equal(0, Read(Status), "late DPD_EN leaves the command busy until its original deadline");
                        Equal(flashFunction, Read(flashCode), "PFlash remains powered while DFlash is busy");
                        RunFor(1);
                    }

                    Equal(Idle | Done, Read(Status), $"late DPD_EN allows the program to finish at 45 us (atDeadline={atDeadline})");
                    CheckPoweredDownFlash("DeepSleep after late DPD_EN", flashCode, PFlashUpper, address);
                    pcu.OnGPIO(0, false);
                    Equal(flashFunction, Read(flashCode), "wake restores PFlash after late DPD_EN");
                    Equal(programmedWord, Read(address), "wake preserves the completed DFlash word");
                    Equal(0, Read(address + 4), "wake preserves the completed DFlash tail");
                    ProgramWord(address + FlashPhraseBytes, ~programmedWord);

                    void EnterDeepSleep()
                    {
                        pcu.OnGPIO(0, true);
                        Equal(0, scu.FastBusFrequency != 0 ? 1u : 0u, "DeepSleep is active before DPD_EN is set");
                        Write(Control, deepPowerDownEnable);
                    }
                }

                void CheckWakeBeforeAcknowledgement()
                {
                    const uint address = DFlashStart + 2 * FlashPhraseBytes;
                    const uint firstWord = 0x13579bdf, secondWord = 0x2468ace0;
                    const uint timeout = 75, lowPowerAcknowledgeReset = 1u << 19;
                    var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                    var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                    var previousTimeout = pcu.LowPowerAcknowledgeTimeoutMicroseconds;
                    pcu.LowPowerAcknowledgeTimeoutMicroseconds = timeout;
                    try
                    {
                        RequestSleep(deep: true, powerDownEnabled: true);
                        Write(Control, Read(Control) | Done);
                        Write(address, firstWord);
                        Write(address + 4, secondWord);
                        Launch(0x02);
                        RunUntilSleep();
                        Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "WFI requested DeepSleep while EFM was busy");
                        Equal(0, Read(Results), "the core is waiting in WFI");
                        Equal(0, Read(Status), "the EFM command is busy while PCU waits for acknowledgement");
                        Equal(1, scu.FastBusFrequency != 0 ? 1u : 0u, "PCU has not entered DeepSleep");

                        Write(NVICPending, wakeIRQ);
                        RunFor(20);
                        Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "wake releases the DeepSleep request from WFI");
                        Equal(0x2a, Read(Results), "the core returns from WFI and executes from PFlash before EFM completion");
                        CheckCommandDeadline(15, "the program operation keeps its 45 us deadline after WFI cancellation");
                        Equal(firstWord, Read(address), "DFlash contains the first programmed word");
                        Equal(secondWord, Read(address + 4), "DFlash contains the second programmed word");

                        RunFor(timeout);
                        Equal(1, scu.FastBusFrequency != 0 ? 1u : 0u, "no delayed DeepSleep after the cancelled WFI");
                        Equal(0, Read(RcuResetStatus) & lowPowerAcknowledgeReset, "the cancelled entry does not raise LPACK");
                        Equal(Idle, Read(Status), "acknowledged DONE does not reappear after the entry deadline");
                        Equal(0, efm.IRQ.IsSet ? 1u : 0u, "no repeated completion interrupt");
                        Equal(firstWord, Read(address), "the programmed phrase remains readable");
                    }
                    finally
                    {
                        pcu.LowPowerAcknowledgeTimeoutMicroseconds = previousTimeout;
                    }
                }

                void CheckSleep(bool deep, bool powerDownEnabled)
                {
                    RequestSleep(deep, powerDownEnabled);
                    if(deep && powerDownEnabled)
                    {
                        Write(DFlashStart, programmedWord);
                        Write(DFlashStart + 4, uint.MaxValue);
                        Launch(0x02);
                    }
                    RunUntilSleep();
                    Equal(0, Read(Results), "WFI remains asleep before the wake interrupt");
                    if(deep && powerDownEnabled)
                    {
                        Equal(0, Read(Status), "DFlash programming is still active");
                        Equal(1, scu.FastBusFrequency != 0 ? 1u : 0u, "busy EFM holds the DeepSleep request");
                        Equal(flashFunction, Read(flashCode), "PFlash stays available while the request waits");
                        RunFor(50);
                        Equal(Idle | Done, Read(Status), "DFlash programming completes before DeepSleep");
                        Equal(1, scu.FastBusFrequency == 0 ? 1u : 0u, "EFM completion permits DeepSleep");
                        CheckPoweredDownFlash("DeepSleep", flashCode, PFlashUpper, DFlashStart);
                    }
                    else
                    {
                        Equal(deep ? 1u : 0u, scu.FastBusFrequency == 0 ? 1u : 0u, "requested CPU sleep mode");
                        Equal(flashFunction, Read(flashCode), "flash remains active without a DeepSleep power-down request");
                        Equal(uint.MaxValue, Read(DFlashStart), "DFlash remains active");
                    }
                    Write(NVICPending, wakeIRQ);
                    RunFor(20);
                    Equal(1, scu.FastBusFrequency != 0 ? 1u : 0u, "interrupt exits DeepSleep");
                    Equal(0x2a, Read(Results), "first post-WFI flash call executes after wake");
                    if(deep && powerDownEnabled)
                    {
                        Equal(programmedWord, Read(DFlashStart), "wake preserves the completed DFlash write");
                        Equal(Idle | Done, Read(Status), "sleep and wake retain the EFM completion status");
                    }
                }

                void RequestSleep(bool deep, bool powerDownEnabled)
                {
                    Write(Results, 0);
                    Write(InstructionData, deep ? 4u : 0u);
                    Write(Control, resetControl | (powerDownEnabled ? deepPowerDownEnable : 0));
                }

                void RunUntilSleep()
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(2u), _ => { });
                    RunFor(10);
                }

            }

            public void CheckBootSwapLowPowerWake()
            {
                const uint flashProbe = 0x100, resetA = 0x180, resetB = 0x1c0;
                const uint markerA = 0x2a, markerB = 0x5a;
                const uint irqHandler = Code + 0x80, powerDownCode = Code + 0xc0;
                const int wakePin = 3;
                const uint irq = 1u << 17, resetControl = 0x00180300, deepPowerDownEnable = 1u << 31;
                const ulong pcuControl = 0x4007e00c, wkuPin = 0x40062000 + wakePin, wkuFlags = 0x40062020;
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
                var image = CreateErasedPFlash();
                PrepareBank(0, resetA, markerA);
                PrepareBank(PFlashUpper, resetB, markerB);
                LoadSyntheticPFlash(image);

                ProgramWord(PersistentDFlash, PersistentDFlashWord);
                Write(Status, Done);
                Launch(BootSwap);
                RunFor(60);
                Equal(Idle | Done, Read(Status), "completed swap leaves bank A mapped before sleep");
                Equal(resetA | 1, Read(ResetVector), "initial vector selects bank A");
                Equal(resetB | 1, Read(PFlashUpper + ResetVector), "bank B vector remains in the upper window");
                Write(RcuResetStatus, Read(RcuResetStatus));
                Write(Results, 0);
                Write(Control, resetControl | deepPowerDownEnable);

                PrepareCPU();
                Write(Vectors + (16 + 17) * sizeof(uint), irqHandler | 1);
                cpu.AssembleBlock(irqHandler, "bx lr");
                cpu.AssembleBlock(Code, $@"
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
wfi
ldr r1, ={flashProbe | 1}
blx r1
ldr r1, ={Results}
str r0, [r1]
wait_for_monitor:
nop
b.n wait_for_monitor");
                cpu.AssembleBlock(powerDownCode, "wfi\nb .");
                Write(NVICEnable, irq);
                cpu.SP = Read(Vectors);
                cpu.PC = Code | 1;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;

                uint resets = 0;
                void CountReset(IMachine _) => resets++;
                machine.MachineReset += CountReset;
                try
                {
                    RunUntilSleep();
                    Equal(0, scu.FastBusFrequency != 0 ? 1u : 0u, "the first guest WFI stops the fast bus");
                    Equal(0, Read(Results), "guest has not reached the flash probe while asleep");
                    CheckPoweredDownFlash("DeepSleep", flashProbe, PFlashUpper + flashProbe, PersistentDFlash);

                    Write(NVICPending, irq);
                    RunFor(20);
                    Equal(0, resets, "IRQ wake from DeepSleep does not reset the machine");
                    Equal(0, Read(RcuResetStatus), "IRQ wake does not report a reset cause");
                    Equal(markerA, Read(Results), $"post-WFI code fetch still executes from bank A (PC={cpu.PC}, ICSR={Read(InterruptState):x}, CFSR={Read(FaultStatus):x})");
                    Equal(Idle | Done, Read(Status), "IRQ wake retains DONE and the current mapping");
                    Equal(resetControl | deepPowerDownEnable, Read(Control), "IRQ wake retains EFM configuration");

                    Write(Control, resetControl); // DPD_EN applies to DeepSleep, not the PowerDown request.
                    Write(pcuControl, 1); // RPMEN selects PowerDown for the next WFI.
                    bus.WriteByte(wkuPin, 0x11); // WKU3 rising edge with the filter off.
                    wku.OnGPIO(wakePin, false);
                    cpu.PC = powerDownCode | 1;
                    RunUntilSleep();
                    Equal(1, pcu.IsPowerDown ? 1u : 0u, "the second guest WFI enters effective PowerDown");
                    Equal(0, resets, "the machine waits for the external wake edge");
                    Equal(markerA, Read(Results), "the original flash result remains in retained SRAM");
                    CheckPoweredDownFlash("PowerDown", flashProbe, PFlashUpper + flashProbe, PersistentDFlash);

                    cpu.InitVectorTableOffset = 0;
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(2u), _ => wku.OnGPIO(wakePin, true));
                    RunFor(30);
                    Equal(1, resets, "WKU3 wakes through exactly one reset");
                    Equal(1, rcu.WasPowerDownWake ? 1u : 0u, "RCU identifies a PowerDown wake rather than SYSRESETREQ");
                    Equal(1u << wakePin, Read(wkuFlags), "WKU3 wake flag survives the reset");
                    Equal(0, Read(RcuResetStatus), "PowerDown wake preserves the prior RSSR value");
                    Equal(resetControl, Read(Control), "wake reset clears DPD_EN and restores EFM control");
                    Equal(Idle | BootInfo, Read(Status), "wake reset clears DONE and activates bank B");
                    Equal(resetB | 1, Read(ResetVector), "bank B supplies the reset vector after remapping");
                    Equal(resetA | 1, Read(PFlashUpper + ResetVector), "bank A moves to the upper window");
                    RunFor(20);
                    Equal(markerB, Read(Results), $"the first PFlash reset handler executes from newly mapped bank B (PC={cpu.PC}, CFSR={Read(FaultStatus):x})");
                    Equal(PersistentDFlashWord, Read(PersistentDFlash), "shared DFlash survives both wake paths");
                }
                finally
                {
                    machine.MachineReset -= CountReset;
                    cpu.IsHalted = true;
                }

                void RunUntilSleep()
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(2u), _ => { });
                    RunFor(10);
                }

                void PrepareBank(uint offset, uint resetHandler, uint marker)
                {
                    WriteImage(offset, 0x20003000);
                    WriteImage(offset + ResetVector, resetHandler | 1);
                    WriteImage(offset + flashProbe, 0x47702000 | marker); // movs r0, #marker; bx lr
                    WriteImage(offset + resetHandler, 0x20004901 | (marker << 16)); // ldr r1, =Results; movs r0, #marker
                    WriteImage(offset + resetHandler + 4, 0xe7fe6008); // str r0, [r1]; b .
                    WriteImage(offset + resetHandler + 8, Results);
                }

                void WriteImage(uint offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)offset), value);
            }

            public void CheckOriginalFlashStartup(uint scheduler)
            {
                const ulong ipcEfmClock = 0x4007d040;
                const uint prefetchAndDeepPowerDown = 0x80008000;
                const uint prescalerMask = 0xffu << 16, prescalerAt120MHz = 60u << 16;
                const uint readWaitStatesMask = 0xfu << 8, twoWaitStates = 2u << 8;
                var systemClock = (YuntuSystemClock)machine["sysbus.scu"];
                var initialControl = Read(Control);
                uint? firstControlWrite = null, ipcAtFirstControlWrite = null;
                var reachedScheduler = false;
                Equal(0, Read(ipcEfmClock) & 1, "IPC16 starts with CLKEN clear");

                bus.SetHookBeforePeripheralWrite<uint>(efm, ObserveControlWrite);
                cpu.AddHook(scheduler, ObserveScheduler);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(150_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(scheduler, ObserveScheduler);
                    bus.SetHookBeforePeripheralWrite<uint>(efm, null);
                }

                Equal(initialControl | prefetchAndDeepPowerDown, firstControlWrite ?? 0,
                    "Original startup enables EFM prefetch and deep power-down before clock initialization");
                Equal(0, (ipcAtFirstControlWrite ?? uint.MaxValue) & 1, "IPC16.CLKEN is clear at the first EFM CTRL store");
                Equal(1, Read(ipcEfmClock) & 1, "The later original clock configuration enables IPC16");
                Equal(120_000_000, (uint)systemClock.CoreClockFrequency, "The original firmware raises the core clock to 120 MHz");
                Equal(prefetchAndDeepPowerDown | prescalerAt120MHz | twoWaitStates,
                    Read(Control) & (prefetchAndDeepPowerDown | prescalerMask | readWaitStatesMask),
                    "Startup preserves the EFM options and updates the operation divider and wait states");
                Equal(1, reachedScheduler ? 1u : 0u, "The original firmware reached the FreeRTOS scheduler");

                uint ObserveControlWrite(uint value, long offset)
                {
                    if(offset == 0 && !firstControlWrite.HasValue)
                    {
                        firstControlWrite = value;
                        ipcAtFirstControlWrite = Read(ipcEfmClock);
                    }
                    return value;
                }

                void ObserveScheduler(ICpuSupportingGdb _, ulong __) => reachedScheduler = true;
            }

            public void CheckOperationClock()
            {
                // The ME05 DFlash FLM and the ME0 SDK both use these timing settings.
                const uint vendorProgramTiming = 0x00060013, vendorEraseTiming = 0x076c9470;
                var resetControl = Read(Control);
                var resetProgramTiming = Read(ProgramTiming);
                var resetEraseTiming = Read(EraseTiming);
                Write(Control, resetControl | Done);

                CheckDFlashProgramDeadline(DFlashStart + 8, 0x02, 45);
                Write(ProgramTiming, vendorProgramTiming);
                Equal(vendorProgramTiming, Read(ProgramTiming), "TIMING1 retains the vendor flash algorithm configuration");
                CheckDFlashProgramDeadline(DFlashStart + 16, 0x02, 45);
                CheckDFlashProgramDeadline(DFlashStart + 24, 0x03, 45);
                Write(ProgramTiming, resetProgramTiming);
                CheckDFlashProgramDeadline(DFlashStart + 32, 0x03, 45);

                StartTimedErase();
                CheckCommandDeadline(16_000, "Reset 48 MHz core clock divided by 24");

                Write(EraseTiming, vendorEraseTiming);
                Equal(vendorEraseTiming, Read(EraseTiming), "TIMING2 retains both vendor erase timings");
                StartTimedErase();
                CheckCommandDeadline(19_000, "The vendor TERASE field selects 38,000 operation ticks");
                Write(EraseTiming, resetEraseTiming);

                Write(Control, (resetControl & ~0xff0000u) | (12u << 16) | Done);
                StartTimedErase();
                CheckCommandDeadline(8_000, "48 MHz core clock divided by 12");

                Write(Control, resetControl | Done);
                StartTimedErase();
                RunFor(4_000);
                Equal(0, Read(Status), "Erase busy before the core clock changes");
                Write(CoreClockDividers, 0x00000001);
                CheckCommandDeadline(6_000, "Remaining erase ticks at 96 MHz divided by 24");

                Write(CoreClockDividers, 0x00010001);
                StartTimedErase();
                RunFor(4_000);
                Equal(0, Read(Status), "Erase busy before the EFM prescaler changes");
                Write(Control, (resetControl & ~0xff0000u) | (48u << 16) | Done);
                CheckCommandDeadline(24_000, "Remaining erase ticks at 48 MHz divided by 48");

                Write(ProgramTiming, vendorProgramTiming);
                Write(EraseTiming, vendorEraseTiming);
                machine.Reset();
                cpu.IsHalted = true;
                Equal(resetControl, Read(Control), "MCU reset restores the EFM prescaler and IRQ control");
                Equal(resetProgramTiming, Read(ProgramTiming), "MCU reset restores the programming pulse settings");
                Equal(resetEraseTiming, Read(EraseTiming), "MCU reset restores the erase timing settings");
                CheckFractionalPLLEraseDeadline(resetControl);
                CheckClockRoundTripDuringProgram(resetControl);
                CheckDeepSleepOperationClock();
            }

            private void CheckDeepSleepOperationClock()
            {
                const ulong clockSource = 0x4007c000, fxoscControl = 0x4007c018, pllControl = 0x4007c020;
                const uint keepInDeepSleep = 2, firmwarePrescaler = 60u << 16, deepPowerDownEnable = 1u << 31;
                const uint fircHz = 96_000_000, pllHz = 120_000_000, word = 0x19473562;
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                var emulation = EmulationManager.Instance.CurrentEmulation;
                var address = DFlashStart + 0x1000;

                // After 10 us, 74 of 90 ticks remain on FIRC and 70 on the PLL.
                CheckSource(usePLL: false, retainPLL: false, remainingNs: 46_250);
                CheckSource(usePLL: true, retainPLL: false, remainingNs: 43_750);
                CheckSource(usePLL: true, retainPLL: true, remainingNs: 35_000);

                void CheckSource(bool usePLL, bool retainPLL, ulong remainingNs)
                {
                    machine.Reset();
                    cpu.IsHalted = true;
                    Write(CoreClockDividers, 0x00000101);
                    if(usePLL)
                    {
                        var retain = retainPLL ? keepInDeepSleep : 0u;
                        Write(fxoscControl, 0x1811 | retain);
                        Write(pllControl, 0x000e0001 | retain);
                        Write(clockSource, 1);
                        RunFor(820); // 500 us FXOSC startup plus 320 us PLL lock.
                    }
                    var source = usePLL ? (retainPLL ? "retained PLL" : "stopped PLL") : "stopped FIRC";
                    Equal(usePLL ? pllHz : fircHz, (uint)scu.CoreClockFrequency, $"{source}: initial core clock");
                    Write(Control, firmwarePrescaler | Done);
                    Write(address, word);
                    Write(address + 4, ~word);
                    Launch(0x03);
                    RunFor(10);
                    pcu.OnGPIO(0, true);
                    Equal(0, (uint)scu.SourceFrequency(1), $"{source}: FIRC stops in DeepSleep");
                    Equal(retainPLL ? pllHz : 0, (uint)scu.SourceFrequency(5), $"{source}: PLL retention");
                    Write(Control, firmwarePrescaler | Done | deepPowerDownEnable);
                    if(!retainPLL)
                    {
                        RunFor(50);
                        Equal(0, Read(Status), $"{source}: no program progress without the selected clock");
                        pcu.OnGPIO(0, false);
                        Equal(fircHz, (uint)scu.CoreClockFrequency, $"{source}: wake resumes on FIRC");
                    }
                    emulation.RunFor(TimeInterval.FromNanoseconds(remainingNs - 1));
                    Equal(0, Read(Status), $"{source}: program busy one ns before completion");
                    Equal(0, efm.IRQ.IsSet ? 1u : 0u, $"{source}: no early completion IRQ");
                    emulation.RunFor(TimeInterval.FromNanoseconds(1));
                    Equal(Idle | Done, Read(Status), $"{source}: program completes after {remainingNs} active ns");
                    Equal(1, efm.IRQ.IsSet ? 1u : 0u, $"{source}: completion IRQ at the deadline");
                    if(retainPLL)
                    {
                        CheckPoweredDownFlash(source, address);
                        pcu.OnGPIO(0, false);
                    }
                    Equal(word, Read(address), $"{source}: completed DFlash word");
                    Equal(~word, Read(address + 4), $"{source}: completed DFlash tail");
                    address += FlashPhraseBytes;
                }
            }

            public void CheckGuestPrescalerAndReset(bool lowVoltage)
            {
                foreach(var afterDeadline in new[] { false, true })
                {
                    CheckGuestPrescalerAndReset(lowVoltage, useBoundary: true, afterDeadline);
                    CheckGuestPrescalerAndReset(lowVoltage, useBoundary: false, afterDeadline);
                }
            }

            private void CheckGuestPrescalerAndReset(bool lowVoltage, bool useBoundary, bool afterDeadline)
            {
                const uint checkpoint = 0x3156af42, nextWord = 0x5107eab2;
                const uint cpuMips = 10, instructionsBeforeStore = 200;
                const uint pendingAddress = DFlashStart + FlashPhraseBytes;
                // The store lands at 20 us. The last 50 operation ticks at 4 MHz end at 32.5 us.
                const ulong deadline = 32_500, instructionTime = 1_000 / cpuMips;
                var resetDelay = afterDeadline ? deadline + instructionTime : deadline - instructionTime;
                var prefixEnd = useBoundary ? "b.n change_prescaler" : "nop";
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                cpu.IsHalted = true;
                var expected = new byte[0x40000];
                Array.Fill(expected, byte.MaxValue);
                var imagePath = TemporaryFilesManager.Instance.GetTemporaryFile("dflash.bin");
                File.WriteAllBytes(imagePath, expected);
                efm.LoadDataFlash(imagePath, persistent: true);
                PrepareCPU();
                cpu.PerformanceInMips = cpuMips;
                var resetControl = Read(Control);
                var newControl = (resetControl & ~0xff0000u) | (12u << 16) | Done;
                ProgramWord(DFlashStart, checkpoint);
                Write(Status, Done);
                Write(Control, resetControl | Done);
                cpu.AssembleBlock(Code, $@"
cpsid i
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r1, #{newControl & 0xffff}
movt r1, #{newControl >> 16}
.rept {instructionsBeforeStore - 6}
nop
.endr
{prefixEnd}
change_prescaler:
str r1, [r0]
.rept 300
nop
.endr
wfi
b .");
                Write(pendingAddress, nextWord);
                Write(pendingAddress + 4, nextWord);
                Launch(0x02);
                uint? statusAtReset = null, controlAtReset = null;
                var irqAtReset = false;
                var resets = 0;
                machine.ScheduleAction(TimeInterval.FromNanoseconds(resetDelay), _ =>
                {
                    controlAtReset = Read(Control);
                    statusAtReset = Read(Status);
                    irqAtReset = efm.IRQ.IsSet;
                    if(lowVoltage)
                    {
                        ((YuntuPowerController)machine["sysbus.pcu"]).OnGPIO(6, true);
                    }
                    else
                    {
                        rcu.RequestPowerOnReset();
                    }
                });
                machine.MachineReset += HaltAtReset;
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(60);
                }
                finally
                {
                    cpu.IsHalted = true;
                    machine.MachineReset -= HaltAtReset;
                }
                Equal(newControl, controlAtReset ?? uint.MaxValue, "The guest wrote the new EFM divider before power interruption");
                var context = $"Power interruption at {resetDelay} ns (branch={useBoundary})";
                Equal(afterDeadline ? Idle | Done : 0u, statusAtReset ?? uint.MaxValue, $"{context}: EFM status");
                Equal(afterDeadline ? 1u : 0u, irqAtReset ? 1u : 0u, $"{context}: completion IRQ");
                Equal(1, (uint)resets, "The interruption requests one MCU reset");
                Equal(1, Read(RcuResetStatus), "The RCU reports POR_LVD");
                Equal(lowVoltage ? 0u : 1u, rcu.WasPowerOnReset ? 1u : 0u, "The reset came from the selected power source");
                Equal(resetControl, Read(Control), "Reset restores the EFM clock and interrupt configuration");
                Equal(Idle, Read(Status), "Reset clears the pending EFM command");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "Reset clears the EFM completion IRQ");
                Equal(checkpoint, Read(DFlashStart), "Reset preserves the previously committed phrase");
                var expectedWord = afterDeadline ? nextWord : uint.MaxValue;
                BinaryPrimitives.WriteUInt32LittleEndian(expected, checkpoint);
                for(uint offset = 0; offset < FlashPhraseBytes; offset += sizeof(uint))
                {
                    Equal(expectedWord, Read(pendingAddress + offset), $"{context}: phrase word at offset {offset}");
                    BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan((int)(FlashPhraseBytes + offset)), expectedWord);
                }
                using var backing = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var saved = new byte[expected.Length];
                backing.ReadExactly(saved);
                if(backing.Length != expected.Length || !saved.SequenceEqual(expected))
                {
                    throw new RecoverableException($"{context}: the DFlash file must contain exactly the completed phrases");
                }

                void HaltAtReset(IMachine _)
                {
                    resets++;
                    cpu.IsHalted = true;
                }
            }

            private void CheckFractionalPLLEraseDeadline(uint resetControl)
            {
                const ulong clockSource = 0x4007c000, clockStatus = 0x4007c008, pllControl = 0x4007c020;
                const uint pllSelected = 1, pllLocked = 1u << 5, fircFractionalPll = 0x000f0610;
                const uint prescalerMask = 0xff0000, prescaleBy55 = 55u << 16;
                const ulong deadline = 16_041_667; // 32,000 erase ticks at 768,000,000/(7 * 55) Hz.

                Write(CoreClockDividers, 0);
                Write(pllControl, fircFractionalPll);
                Write(clockSource, pllSelected);
                RunFor(374);
                Equal(pllSelected | pllLocked, Read(clockStatus) & (3u | pllLocked), "the fractional PLL drives CORE_CLK");
                Equal(32_000, Read(EraseTiming) & 0xffff, "TERASE uses the documented reset setting");
                Write(Control, (resetControl & ~prescalerMask) | prescaleBy55 | Done);
                StartTimedErase();

                var emulation = EmulationManager.Instance.CurrentEmulation;
                emulation.RunFor(TimeInterval.FromNanoseconds(deadline - 1));
                Equal(0, Read(Status), "fractional PLL erase is busy one nanosecond before the deadline");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "fractional PLL erase does not raise DONE early");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                Equal(Idle | Done, Read(Status), "fractional PLL erase completes at the exact deadline");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "fractional PLL erase raises the completion IRQ");

                Write(Control, (resetControl & ~prescalerMask) | (54u << 16) | Done);
                StartTimedErase();
                emulation.RunFor(TimeInterval.FromNanoseconds(15_750)); // 32 operation cycles at prescaler 54.
                Equal(0, Read(Status), "the second erase is busy when the prescaler changes");
                Write(Control, (resetControl & ~prescalerMask) | (56u << 16) | Done);
                emulation.RunFor(TimeInterval.FromNanoseconds(16_316_999));
                Equal(0, Read(Status), "the remaining 31968 ticks are still pending one nanosecond early");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                Equal(Idle | Done, Read(Status), "the remaining 31968 ticks take exactly 16317000 ns after the change");
            }

            private void CheckClockRoundTripDuringProgram(uint resetControl)
            {
                const ulong clockSource = 0x4007c000, clockStatus = 0x4007c008, pllControl = 0x4007c020;
                const uint pllSelected = 1, pllLocked = 1u << 5, fractionalPll = 0x00180a11;
                const uint prescalerMask = 0xff0000, prescalePll = 55u << 16, prescaleFirc = 48u << 16;
                const uint phrase = DFlashStart + 0x800, firstWord = 0x12345678, secondWord = 0x89abcdef;
                const ulong fircWindow = 120, deadline = 45_374;
                var emulation = EmulationManager.Instance.CurrentEmulation;

                Write(CoreClockDividers, 0x00000101); // Undivided CORE_CLK, with both bus clocks divided.
                Write(clockSource, 0);
                Write(pllControl, fractionalPll); // FIRC × 25 / (2 × 11) = 1.2 GHz / 11, retained when deselected.
                Write(clockSource, pllSelected);
                RunFor(600);
                Equal(pllLocked | pllSelected, Read(clockStatus) & (pllLocked | 3), "the fractional PLL is ready for programming");

                Write(Control, (resetControl & ~prescalerMask) | prescalePll | Done);
                Equal(uint.MaxValue, Read(phrase), "the DFlash phrase starts erased before the clock round trip");
                Write(phrase, firstWord);
                Write(phrase + 4, secondWord);
                Launch(0x03);
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                Write(clockSource, 0);
                Write(Control, (resetControl & ~prescalerMask) | prescaleFirc | Done);
                Equal(pllLocked, Read(clockStatus) & (pllLocked | 3), "FIRC drives CORE_CLK while the PLL stays locked");
                emulation.RunFor(TimeInterval.FromNanoseconds(fircWindow));
                Write(clockSource, pllSelected);
                Write(Control, (resetControl & ~prescalerMask) | prescalePll | Done);
                Equal(pllLocked | pllSelected, Read(clockStatus) & (pllLocked | 3), "programming resumes on the retained PLL");

                // Ninety operation cycles take 45375 ns on the PLL. FIRC gains one ns over the 120 ns interval.
                emulation.RunFor(TimeInterval.FromNanoseconds(deadline - fircWindow - 2));
                Equal(0, Read(Status), "the DFlash program remains busy at 45373 ns after the clock round trip");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "the DFlash completion interrupt is still low at 45373 ns");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                Equal(Idle | Done, Read(Status), "the clock round trip preserves the exact DFlash deadline at 45374 ns");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "the DFlash completion interrupt asserts at 45374 ns");
                Equal(firstWord, Read(phrase), "the first programmed DFlash word is readable at the deadline");
                Equal(secondWord, Read(phrase + 4), "the second programmed DFlash word is readable at the deadline");
            }

            public void CheckECC()
            {
                const uint reportedAddress = 0x80100, savedAddress = 0x50108;
                const uint eccFlags = CorrectableError | UncorrectableError;
                const uint interruptMask = DoneInterrupt | AccessErrorInterrupt | ECCInterrupt;
                var resetControl = Read(Control);
                Equal(0, Read(ErrorAddress), "ERR_ADDR reset value");
                Write(ErrorAddress, savedAddress);
                efm.ReportCorrectableECCError();
                Equal(Idle | CorrectableError, Read(Status), "Correctable ECC flag is latched while masked");
                Equal(savedAddress, Read(ErrorAddress), "Correctable ECC leaves ERR_ADDR unchanged");
                Equal(0, Read(NVICPending) & interruptMask, "Masked ECC has no pending IRQ");
                Write(Control, resetControl | UncorrectableError);
                Equal(0, Read(NVICPending) & interruptMask, "UNRECOVERRIE cannot expose RECOVERR");

                efm.ReportUncorrectableECCError(reportedAddress);
                Equal(Idle | eccFlags, Read(Status), "The ECC flags can be set independently");
                Equal(reportedAddress, Read(ErrorAddress), "ERR_ADDR reports the main flash fault");
                Equal(ECCInterrupt, Read(NVICPending) & interruptMask, "Uncorrectable ECC uses only IRQ21");
                Write(Status, UncorrectableError);
                Equal(Idle | CorrectableError, Read(Status), "W1C preserves the other ECC flag");
                Equal(0, efm.ECCIRQ.IsSet ? 1u : 0u, "Remaining masked ECC is not asserted");
                Equal(reportedAddress, Read(ErrorAddress), "W1C preserves ERR_ADDR");
                Write(NVICClearPending, ECCInterrupt);
                Write(Control, resetControl | CorrectableError | AccessError | Done);
                Equal(ECCInterrupt, Read(NVICPending) & interruptMask, "Unmasking a pending correction asserts IRQ21");

                Write(Command, 0x10);
                Equal(ECCInterrupt | AccessErrorInterrupt, Read(NVICPending) & interruptMask,
                    "Access collision and ECC assert separate IRQs");
                PrepareCPU();
                Write(Vectors + (16 + 21) * 4, ECCHandler | 1);
                cpu.AssembleBlock(Code, "cpsie i\nb .");
                cpu.AssembleBlock(ECCHandler, @"
ldr r0, =0x40010000
ldr r1, [r0, #4]
ldr r2, =0x20000500
str r1, [r2]
ldr r3, [r0, #0x30]
str r3, [r2, #4]
mrs r3, ipsr
str r3, [r2, #8]
and r1, r1, #6
str r1, [r0, #4]
bx lr
");
                cpu.IsHalted = false;
                RunFor(20);
                Write(NVICEnable, ECCInterrupt);
                RunFor(20);
                Equal(Idle | CorrectableError | AccessError, Read(Results), "Firmware ISR reads both pending flags");
                Equal(reportedAddress, Read(Results + 4), "Firmware ISR reads the latched ECC address");
                Equal(16 + 21, Read(Results + 8), "Cortex-M enters the IRQ21 exception");
                Equal(Idle | AccessError, Read(Status), "Firmware W1C clears only ECC flags");
                Equal(AccessErrorInterrupt, Read(NVICPending) & interruptMask, "IRQ19 remains pending after the ECC ISR");
                cpu.IsHalted = true;
                machine.Reset();
                Equal(Idle, Read(Status), "MCU reset clears EFM errors");
                Equal(0, Read(ErrorAddress), "MCU reset clears ERR_ADDR");

                Write(Control, resetControl | CorrectableError);
                efm.ReportUncorrectableECCError(DFlashStart + 0x100);
                Equal(Idle | UncorrectableError, Read(Status), "An uncorrectable DFlash error latches UNRECOVERR");
                Equal(0, Read(NVICPending) & interruptMask, "A masked DFlash error does not assert an interrupt");

                efm.ReportCorrectableECCError();
                Equal(Idle | eccFlags, Read(Status), "A correction can coexist with the DFlash error");
                Equal(ECCInterrupt, Read(NVICPending) & interruptMask, "The enabled correction asserts IRQ21");
                Write(Status, CorrectableError);
                Equal(Idle | UncorrectableError, Read(Status), "Clearing RECOVERR preserves the DFlash error");
                Equal(0, efm.ECCIRQ.IsSet ? 1u : 0u, "The remaining masked DFlash error keeps IRQ21 low");

                Write(NVICClearPending, ECCInterrupt);
                Write(Control, resetControl | UncorrectableError);
                Equal(ECCInterrupt, Read(NVICPending) & interruptMask, "Unmasking the DFlash error asserts IRQ21");
                Write(Status, UncorrectableError);
                Equal(Idle, Read(Status), "W1C acknowledges the DFlash error");
                Equal(0, efm.ECCIRQ.IsSet ? 1u : 0u, "Acknowledging the DFlash error releases IRQ21");
            }

            public void CheckCommandSequence()
            {
                const uint phrase = DFlashStart, data = 0x19473562, verifyProgram = 0x03;
                const uint key = 0xfd9573f5;
                const uint definedControlBits = 0x9fff8f0f;

                var resetControl = Read(Control);
                Write(Control, uint.MaxValue);
                Equal(definedControlBits, Read(Control), "CTRL retains only the fields defined by the ME0 register map");
                Write(Control, resetControl | ~definedControlBits);
                Equal(resetControl, Read(Control), "Reserved CTRL writes leave timing and the IRQ masks unchanged");
                Write(Control, resetControl | AccessError | Done);
                Write(phrase, data);
                Write(phrase + 4, uint.MaxValue);
                Write(CommandUnlock, key);
                Equal(Idle, Read(Status + MirrorOffset), "Reading mirrored EFM status disarms the command without raising an error");
                Write(Command, verifyProgram);
                CheckFlashErrorLine(Idle | AccessError, true, "Intervening EFM read rejects programming");
                Equal(uint.MaxValue, Read(phrase), "Rejected programming leaves the phrase erased");
                Write(Status, AccessError);

                Write(phrase, data);
                Write(phrase + 4, uint.MaxValue);
                Write(CommandUnlock, key);
                Write(ProgramTiming, 0x00060012);
                Write(Command, verifyProgram);
                CheckFlashErrorLine(Idle | AccessError, true, "Intervening EFM write rejects programming");
                Equal(uint.MaxValue, Read(phrase), "The rejected write has no flash side effects");
                Write(Status, AccessError);

                Write(phrase, data);
                Write(phrase + 4, uint.MaxValue);
                Write(CommandUnlock, key);
                Read(Status);
                Launch(verifyProgram);
                Equal(0, Read(Status), "A fresh adjacent unlock and command run");
                Write(Status, Idle | BootInfo);
                Equal(0, Read(Status), "Writing the read-only STS fields leaves EFM busy in bank A");
                RunFor(100);
                CheckStatusAndWord(Idle | Done, phrase, data, "The accepted command programs the phrase");
                Equal(uint.MaxValue, Read(phrase + 4), "The adjacent phrase word retains the requested value");
                Write(Status, Idle | BootInfo);
                Equal(Idle | Done, Read(Status), "Writing the read-only STS fields preserves the latched completion");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "The completion IRQ stays high until DONE is acknowledged");
                Write(Status, Done);

                Write(phrase + 8, data);
                Write(phrase + 12, uint.MaxValue);
                Write(Command, verifyProgram);
                CheckFlashErrorLine(Idle | AccessError, true, "The previous command cannot authorize a second launch");
                Equal(uint.MaxValue, Read(phrase + 8), "A launch without a fresh unlock leaves its phrase intact");

                Write(Status, AccessError);
                Write(phrase + 8, data);
                Write(phrase + 12, uint.MaxValue);
                Write(Command, 0); // The ME0 SDK clears its write buffer with CMD=0 before staging.
                Launch(verifyProgram);
                CheckFlashErrorLine(Idle | AccessError, true, "The no-op command discards both staged words");
                Equal(uint.MaxValue, Read(phrase + 8), "The cleared buffer does not program flash");

                Write(Status, AccessError);
                Write(phrase + 8, data);
                Write(phrase + 12, uint.MaxValue);
                var started = new List<byte>();
                efm.CommandStarted += started.Add;
                try
                {
                    Launch(verifyProgram);
                    Equal(0, Read(Status), "The original program is busy");
                    Launch(0x10);
                }
                finally
                {
                    efm.CommandStarted -= started.Add;
                }
                Equal(1, (uint)started.Count, "A rejected erase must not signal another command start");
                Equal(verifyProgram, started[0], "Only the accepted program starts");
                CheckFlashErrorLine(AccessError, true, "A second command while busy asserts ACCERR immediately");
                Equal(verifyProgram, Read(Command), "A rejected launch cannot replace the active command");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "The completion IRQ stays low while the original command runs");
                RunFor(45);
                CheckStatusAndWord(Idle | Done | AccessError, phrase + 8, data, "The original command completes with ACCERR latched");
                Equal(data, Read(phrase), "The rejected erase preserves earlier programmed data");
                Write(Status, AccessError);
                CheckFlashErrorLine(Idle | Done, false, "W1C lowers the access error IRQ");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "Clearing ACCERR leaves the completion IRQ high");
                Write(Status, Done);
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "W1C lowers the completion IRQ independently");

                const uint interruptedPhrase = phrase + 16, replacement = 0xf023489b;
                Write(interruptedPhrase, data);
                Write(interruptedPhrase + 4, 0);
                Launch(verifyProgram);
                RunFor(20);
                Equal(0, Read(Status), "DFlash programming is still busy before MCU reset");

                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle, Read(Status), "MCU reset returns EFM to idle");
                Equal(0, Read(Command), "MCU reset restores the documented CMD value after interrupting a command");
                Equal(data, Read(phrase), "MCU reset preserves the completed DFlash phrase");
                Equal(uint.MaxValue, Read(interruptedPhrase), "MCU reset discards the incomplete DFlash word");
                Equal(uint.MaxValue, Read(interruptedPhrase + 4), "MCU reset discards the incomplete DFlash tail");

                Write(Control, Read(Control) | Done);
                Write(interruptedPhrase, replacement);
                Write(interruptedPhrase + 4, uint.MaxValue);
                Launch(verifyProgram);
                RunFor(25);
                Equal(0, Read(Status), "The interrupted command's deadline leaves the new command busy");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "The interrupted command's deadline leaves the completion IRQ low");
                CheckCommandDeadline(20, "The new DFlash command takes the full 45 microseconds after reset");
                Equal(replacement, Read(interruptedPhrase), "Only the new command programs the DFlash word");
                Equal(uint.MaxValue, Read(interruptedPhrase + 4), "The new command does not commit the discarded DFlash tail");

                var pendingPhrase = interruptedPhrase + FlashPhraseBytes;
                InterruptProgramAtDeadline(pendingPhrase, efm.Reset);
                Equal(uint.MaxValue, Read(pendingPhrase), "The queued completion cannot program a phrase discarded by reset");
                Equal(uint.MaxValue, Read(pendingPhrase + 4), "The discarded phrase tail remains erased");
                Equal(Idle, Read(Status), "The queued completion cannot republish DONE after reset");

                machine.Reset();
                cpu.IsHalted = true;
                CheckPowerDownAtProgramDeadline(pendingPhrase);
                Equal(replacement, Read(interruptedPhrase), "The completed phrase survives PowerDown and wake");
            }

            private void CheckPowerDownAtProgramDeadline(uint phrase)
            {
                const int wakePin = 3;
                const ulong pcuControl = 0x4007e00c, wkuPin = 0x40062000 + wakePin, wkuFlags = 0x40062020;
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
                Write(pcuControl, 1);
                bus.WriteByte(wkuPin, 0x11); // Unfiltered rising edge on WKU3.
                wku.OnGPIO(wakePin, false);
                Write(Control, Read(Control) | Done);

                InterruptProgramAtDeadline(phrase, () => pcu.OnGPIO(0, true));
                Equal(1, pcu.IsPowerDown ? 1u : 0u, "PowerDown takes effect at the shared deadline");
                Equal(0, Read(Status), "The queued EFM completion cannot set DONE with the flash powered down");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "The interrupted program cannot assert the completion IRQ");

                machine.ScheduleAction(TimeInterval.FromMicroseconds(2u), _ => wku.OnGPIO(wakePin, true));
                RunFor(30);
                Equal(1, rcu.WasPowerDownWake ? 1u : 0u, "WKU3 wakes the MCU through a PowerDown reset");
                Equal(1u << wakePin, Read(wkuFlags), "WKU3 records the wake edge");
                Equal(Idle, Read(Status), "Wake returns EFM to idle without DONE");
                Equal(uint.MaxValue, Read(phrase), "PowerDown discards the uncommitted phrase");
                Equal(uint.MaxValue, Read(phrase + 4), "The interrupted phrase tail stays erased after wake");
            }

            private void InterruptProgramAtDeadline(uint phrase, Action interrupt, uint data = 0x71a603d5)
            {
                const uint wordTransfers = 0x02020004;
                const uint fourCycles = 2u << 4, doneInterrupt = 1u << 15;
                const ulong programNanoseconds = 45_000, dmaNanoseconds = 167;
                var emulation = EmulationManager.Instance.CurrentEmulation;
                var completion = (GPIO)dma.Connections[0];
                var completions = 0u;

                Equal(uint.MaxValue, Read(phrase), "The DFlash phrase starts erased before the shared deadline");
                Write(DMAClockGate, 1);
                Write(InstructionData, data);
                Write(DMAResult, 0);
                Write(DMADescriptor, InstructionData);
                Write(DMADescriptor + 4, wordTransfers);
                Write(DMADescriptor + 8, 4);
                Write(DMADescriptor + 0x10, DMAResult);
                Write(DMADescriptor + 0x14, 0x00010004);
                Write(DMADescriptor + 0x1c, 0x00010000 | doneInterrupt | fourCycles);

                Write(phrase, data);
                Write(phrase + 4, 0);
                Launch(0x03);
                completion.AddStateChangedHook(OnCompletion);
                try
                {
                    // Two four-cycle DMA waits round to 167 ns at the reset 48 MHz core clock.
                    emulation.RunFor(TimeInterval.FromNanoseconds(programNanoseconds - dmaNanoseconds));
                    Write(DMAStart, 1);
                    emulation.RunFor(TimeInterval.FromNanoseconds(dmaNanoseconds - 1));
                    Equal(data, Read(DMAResult), "The DMA copy reaches SRAM before the shared deadline");
                    Equal(0, Read(DMADone), "The DMA is still in its final bandwidth wait");
                    Equal(0, completions, "The DMA interrupt stays low one nanosecond before the shared deadline");
                    emulation.RunFor(TimeInterval.FromNanoseconds(1));
                }
                finally
                {
                    completion.RemoveStateChangedHook(OnCompletion);
                }

                Equal(1, completions, "The DMA raises its interrupt exactly once at the shared deadline");

                void OnCompletion(bool asserted)
                {
                    if(!asserted)
                    {
                        return;
                    }
                    Equal(0, Read(Status), "The EFM callback has not yet run when the DMA completes");
                    completions++;
                    interrupt();
                }
            }

            public void CheckProtection()
            {
                const uint neighbor = DFlashStart + 0x2000, data = 0x13579bdf;
                Write(Control, Read(Control) | AccessError | Done);
                ProgramWord(DFlashStart, data);
                ProgramWord(neighbor, data);
                Write(DFlashProtection, ~1u);
                Write(DFlashProtection, uint.MaxValue);
                Equal(~1u, Read(DFlashProtection), "DFlash protection bits cannot be restored by software");
                CheckProtectedCommand(DFlashStart + 8, 0x03, "DFlash program");
                CheckProtectedCommand(DFlashStart, 0x10, "DFlash sector erase");
                EraseSector(neighbor);
                CheckStatusAndWord(Idle | Done, neighbor, uint.MaxValue, "Adjacent DFlash region erases normally");
                Equal(data, Read(DFlashStart), "Adjacent erase preserves the protected data");

                Write(Protection, ~1u);
                CheckProtectedCommand(PFlashUpper, 0x02, "PFlash program");
                CheckProtectedCommand(PFlashUpper, 0x11, "PFlash sector erase");
                EraseSector(PFlashUpper + 0x4000);
                CheckStatusAndWord(Idle | Done, PFlashUpper + 0x4000, uint.MaxValue,
                    "Adjacent PFlash region erases normally");

                // The ME0 register map assigns each ADDR_PROT bit 1/32 of its block.
                const uint lastRegion = DFlashStart + 0x3e000, precedingSector = lastRegion - 0x400;
                const uint lastBit = 1u << 31;
                ProgramWord(lastRegion, data);
                Write(DFlashProtection, ~lastBit);
                Equal(~(lastBit | 1u), Read(DFlashProtection), "Bit 31 adds protection without restoring bit 0");
                CheckProtectedCommand(lastRegion, 0x11, "First sector covered by DFlash protection bit 31");
                CheckProtectedCommand(DFlashStart + 0x40000 - FlashPhraseBytes, 0x03,
                    "Last phrase covered by DFlash protection bit 31");
                ProgramWord(lastRegion - FlashPhraseBytes, data);
                EraseSector(precedingSector);
                CheckStatusAndWord(Idle | Done, lastRegion - FlashPhraseBytes, uint.MaxValue,
                    "The sector immediately below DFlash protection bit 31 erases normally");
                Equal(data, Read(lastRegion), "The adjacent erase preserves data protected by bit 31");
            }

            public void CheckNVRProtection()
            {
                var imagePath = TemporaryFilesManager.Instance.GetTemporaryFile("cus-nvr.bin");
                const uint address = 0x10030008, tag = 0x5a5a5a5a;
                const uint block0Mask = ~1u, block1Mask = ~2u;
                const ulong block0Protection = Control + 0x24;
                var phrases = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(phrases.AsSpan(), block0Mask);
                BinaryPrimitives.WriteUInt32LittleEndian(phrases.AsSpan(4), tag);
                BinaryPrimitives.WriteUInt32LittleEndian(phrases.AsSpan(8), block1Mask);
                BinaryPrimitives.WriteUInt32LittleEndian(phrases.AsSpan(12), tag ^ 1);
                File.WriteAllBytes(imagePath, phrases);
                efm.LoadNvrReadImage(imagePath, address);
                Equal(block0Mask, Read(block0Protection), "Valid CUS_NVR tag sets the PFlash0 mask at startup");
                Equal(uint.MaxValue, Read(Protection), "Invalid tag leaves PFlash1 unprotected");
                Equal(uint.MaxValue, Read(DFlashProtection), "An absent phrase leaves DFlash unprotected");

                Write(block0Protection, ~2u);
                efm.Reset();
                Equal(block0Mask, Read(block0Protection), "Reset restores the NVR mask and clears volatile protection");
                Write(Control, Read(Control) | AccessError | Done);
                CheckProtectedCommand(0, 0x03, "CUS_NVR protected PFlash0 word");
                ProgramWord(PFlashUpper + 0x4000, 0x13579bdf);

                BinaryPrimitives.WriteUInt32LittleEndian(phrases.AsSpan(12), tag);
                File.WriteAllBytes(imagePath, phrases.AsSpan(8).ToArray());
                efm.LoadNvrReadImage(imagePath, address + FlashPhraseBytes);
                efm.Reset();
                Equal(uint.MaxValue, Read(block0Protection), "A missing PROT0 phrase leaves the reset mask");
                Equal(block1Mask, Read(Protection), "A partial CUS_NVR image supplies the PFlash1 mask");
                Write(Control, Read(Control) | AccessError | Done);
                CheckProtectedCommand(PFlashUpper + 0x4000, 0x10, "CUS_NVR protected PFlash1 sector");
            }

            public void CheckDFlashProgramming()
            {
                const uint address = DFlashStart + 0x400, firstWord = 0x5a5af0f0, secondWord = 0x12345678;
                Write(Control, Read(Control) | Done | AccessError);
                ProgramWord(address, firstWord);
                Write(Status, Done | AccessError);
                Write(address, secondWord);
                Launch(0x13);
                CheckFlashErrorLine(Idle | AccessError, true, "DFlash rejects block erase with verify");
                CheckEraseAddress(null, "Rejected block erase");
                Equal(firstWord, Read(address), "Rejected block erase leaves DFlash accessible and unchanged");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "Rejected block erase does not assert completion IRQ");
                Write(Status, AccessError);
                foreach(var (program, requested) in new[] { (0x02u, 0x5050e0e0u), (0x03u, uint.MaxValue) })
                {
                    Write(Status, Done | Fail);
                    Write(address, requested);
                    Write(address + 4, secondWord);
                    Launch(program);
                    Equal(0, Read(Status), $"Command 0x{program:x2} starts with both words staged");
                    RunFor(100);
                    CheckStatusAndWord(Idle | Done | Fail, address, firstWord,
                        $"Command 0x{program:x2} fails on the programmed phrase");
                    Equal(uint.MaxValue, Read(address + 4), "Failure preserves even the erased half of the phrase");
                    Equal(1, efm.IRQ.IsSet ? 1u : 0u, "Program failure asserts the completion IRQ");
                    Equal(0, efm.ErrorIRQ.IsSet ? 1u : 0u, "Program failure leaves the access error IRQ low");
                }

                Write(Status, Done | Fail);
                Write(address + FlashPhraseBytes, 0);
                Launch(0x10);
                CheckEraseAddress((int)address, "DFlash sector erase");
                CheckCommandDeadline(16_000, "DFlash sector erase with reset timing");
                CheckEraseAddress(null, "Completed sector erase");
                Write(address, firstWord);
                Write(address + 4, secondWord);
                Launch(0x02);
                CheckEraseAddress(null, "DFlash programming");
                RunFor(100);
                CheckStatusAndWord(Idle | Done, address, firstWord, "Programming succeeds after sector erase");
                Equal(secondWord, Read(address + 4), "Successful program changes both words");

                const int dataFlashBytes = 0x40000;
                ProgramWord(DFlashStart, firstWord);
                ProgramWord(DFlashStart + dataFlashBytes - FlashPhraseBytes, firstWord);
                ProgramWord(PFlashUpper, secondWord);
                Write(Status, Done);
                Write(address, secondWord);
                Launch(0x12); // ME05 DFlash FLM EraseChip command.
                CheckFlashErrorLine(0, false, "DFlash block erase starts without ACCERR");
                CheckEraseAddress((int)DFlashStart, "DFlash block erase");
                Equal(secondWord, Read(PFlashUpper), "PFlash stays accessible during a DFlash block erase");
                CheckCommandDeadline(16_000, "DFlash block erase with reset timing");
                CheckEraseAddress(null, "Completed block erase");
                if(!bus.ReadBytes(DFlashStart, dataFlashBytes).All(octet => octet == byte.MaxValue))
                {
                    throw new RecoverableException("DFlash block erase left programmed bytes");
                }
                Equal(secondWord, Read(PFlashUpper), "DFlash block erase preserves PFlash");

                void CheckEraseAddress(int? expected, string description)
                {
                    var actual = efm.ActiveEraseAddress;
                    if(actual != expected)
                    {
                        throw new RecoverableException($"{description}: expected erase address {expected?.ToString("x") ?? "none"}, " +
                            $"got {actual?.ToString("x") ?? "none"}");
                    }
                }
            }

            public void CheckDFlashGuestDeadline() => CheckGuestDeadline(DFlashStart);

            public void CheckPFlashGuestDeadline()
            {
                LoadSyntheticPFlash();
                CheckGuestDeadline(PFlashUpper);
            }

            public void CheckGuestStaging(StagingCase scenario)
            {
                const uint low = 0x12, high = 0x34, extra = 0x56;
                const int irq = 17, exception = 16 + irq;
                var watchSecond = scenario != StagingCase.Overflow;
                var flash = (YuntuDataFlash)machine["sysbus.dataFlash"];
                var registers = watchSecond ? "{r1-r2}" : "{r1-r3}";
                PrepareCPU();
                if(scenario == StagingCase.Interrupted)
                {
                    // This separate STR really repeats the first word and must reach EFM.
                    Write(Vectors + exception * 4, BusFaultHandler | 1);
                    cpu.AssembleBlock(BusFaultHandler, "str r1, [r0]\nbx lr");
                    Write(NVICEnable, 1u << irq);
                }
                Write(Control, Read(Control) | AccessError | Done);
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(Code, $@"
movw r0, #{DFlashStart & 0xffff}
movt r0, #{DFlashStart >> 16}
movs r1, #{low}
movs r2, #{high}
movs r3, #{extra}
stmia.w r0!, {registers}
wfi
b .");
                var writes = new List<(long Offset, uint Value, uint Exception)>();
                var edges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value, (uint)cpu.CPSR & 0x1ff));
                    return value;
                }
                void RecordError(bool highLevel) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, highLevel));

                var watchHits = 0u;
                void WatchHighWord(ICpuSupportingGdb writer, ulong address, SysbusAccessWidth width, ulong value)
                {
                    if(++watchHits == 2)
                    {
                        cpu.IsHalted = true;
                    }
                    else if(scenario == StagingCase.Interrupted)
                    {
                        Write(NVICPending, 1u << irq);
                    }
                }

                if(watchSecond)
                {
                    bus.AddWatchpointHook(DFlashStart + 4, SysbusAccessWidth.DoubleWord, Access.Write, WatchHighWord);
                }
                bus.SetHookBeforePeripheralWrite<uint>(flash, RecordWrite);
                efm.ErrorIRQ.AddStateChangedHook(RecordError);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(2);
                }
                finally
                {
                    cpu.IsHalted = true;
                    efm.ErrorIRQ.RemoveStateChangedHook(RecordError);
                    bus.SetHookBeforePeripheralWrite<uint>(flash, null);
                    if(watchSecond)
                    {
                        bus.RemoveWatchpointHook(DFlashStart + 4, WatchHighWord);
                    }
                }

                if(watchSecond)
                {
                    Equal(1, watchHits, "The second STMIA word triggers the write watchpoint exactly once");
                }
                var expected = new List<(long, uint, uint)> { (0, low, 0), (4, high, 0) };
                if(scenario == StagingCase.Interrupted) expected.Insert(1, (0, low, exception));
                if(scenario == StagingCase.Overflow) expected.Add((8, extra, 0));
                var error = scenario != StagingCase.Watched;
                if(!writes.SequenceEqual(expected) || edges.Count != (error ? 1 : 0) || (error && edges[0] != (500UL, true)))
                {
                    throw new RecoverableException($"{scenario}: expected {string.Join(", ", expected)}, got {string.Join(", ", writes)}, ACCERR edges {string.Join(", ", edges)}");
                }
                Equal(DFlashStart + (watchSecond ? FlashPhraseBytes : 12), (uint)cpu.GetRegister(0).RawValue, "STMIA writeback");
                CheckFlashErrorLine(error ? Idle | AccessError : Idle, error, $"{scenario} staging status");
                if(error)
                {
                    Write(Status, AccessError);
                    CheckFlashErrorLine(Idle, false, "W1C acknowledges the rejected word");
                }
                Launch(0x03);
                CheckCommandDeadline(45, "Programming the staged STMIA phrase");
                Equal(low, Read(DFlashStart), "STMIA preserves the first word");
                Equal(high, Read(DFlashStart + 4), "STMIA preserves the second word");
                Equal(uint.MaxValue, Read(DFlashStart + FlashPhraseBytes), "The next phrase stays erased");
            }

            public void CheckGuestBusyAccess(bool programFlash, bool read)
            {
                cpu.IsHalted = true;
                if(programFlash)
                {
                    LoadSyntheticPFlash();
                }
                var first = programFlash ? PFlashUpper : DFlashStart;
                RunGuestBusyAccess(first, read, watchWrite: false);
                if(!read)
                {
                    machine.Reset();
                    cpu.IsHalted = true;
                    // Reset preserves the three phrases programmed by the unobserved trial.
                    RunGuestBusyAccess(first + 3 * FlashPhraseBytes, read: false, watchWrite: true);
                }
            }

            private void RunGuestBusyAccess(uint first, bool read, bool watchWrite)
            {
                const uint firstWord = 0x12345678, firstTail = 0x89abcdef, savedWord = 0x3156af42, savedTail = 0x5107eab2;
                const uint retryWord = 0x4ea56c1d, instructionsBeforeAccess = 449;
                const uint entry = 0x20001000; // The straight-line prefix would overlap the BusFault handler at Code + 0x100.
                var second = first + FlashPhraseBytes;
                var retry = second + FlashPhraseBytes;
                var target = read ? first : second;
                if(read)
                {
                    PrepareFaultHandler();
                }
                else
                {
                    ProgramWord(second, savedWord, savedTail);
                    Write(Status, Done);
                    PrepareCPU();
                }
                Write(Vectors + 4, entry | 1);
                Write(Control, Read(Control) | AccessError | Done);
                cpu.PerformanceInMips = 10;
                var access = read ? $@"
ldr.n r1, [r0]
movw r3, #{Status & 0xffff}
movt r3, #{Status >> 16}
ldr.n r4, [r3]
movs r2, #{AccessError}
str.n r2, [r3]
ldr.n r2, [r0, #4]" : "str.n r1, [r0]";
                cpu.AssembleBlock(entry, $@"
{(read ? "cpsie i" : "cpsid i")}
movw r0, #{target & 0xffff}
movt r0, #{target >> 16}
movs r1, #0
.rept {instructionsBeforeAccess - 4}
nop
.endr
{access}
wfi
b .");
                Write(first, firstWord);
                Write(first + 4, firstTail);
                var start = machine.ClockSource.CurrentValue.Ticks;
                var edges = new List<(string Signal, ulong Time)>();
                void RecordError(bool high)
                {
                    if(high) edges.Add(("ACCERR", machine.ClockSource.CurrentValue.Ticks - start));
                }
                void RecordDone(bool high)
                {
                    if(high) edges.Add(("DONE", machine.ClockSource.CurrentValue.Ticks - start));
                }

                var writeHits = 0u;
                void RecordWrite(ICpuSupportingGdb writer, ulong address, SysbusAccessWidth width, ulong value)
                {
                    if(++writeHits == 2)
                    {
                        // Stop a retry loop without modifying the list Renode is enumerating.
                        cpu.IsHalted = true;
                    }
                }

                if(watchWrite)
                {
                    bus.AddWatchpointHook(target, SysbusAccessWidth.DoubleWord, Access.Write, RecordWrite);
                }
                efm.ErrorIRQ.AddStateChangedHook(RecordError);
                efm.IRQ.AddStateChangedHook(RecordDone);
                try
                {
                    Launch(0x03);
                    cpu.IsHalted = false;
                    RunFor(50);
                }
                finally
                {
                    cpu.IsHalted = true;
                    efm.IRQ.RemoveStateChangedHook(RecordDone);
                    efm.ErrorIRQ.RemoveStateChangedHook(RecordError);
                    if(watchWrite)
                    {
                        bus.RemoveWatchpointHook(target, RecordWrite);
                    }
                }

                if(watchWrite)
                {
                    Equal(1, writeHits, "The guest store triggers the write watchpoint exactly once");
                }
                if(edges.Count != 2 || edges[0] != ("ACCERR", 44_900UL) || edges[1] != ("DONE", 45_000UL))
                {
                    throw new RecoverableException($"Expected ACCERR at 44900 ns and DONE at 45000 ns, got {string.Join(", ", edges)}");
                }
                if(read)
                {
                    Equal(0x8200, Read(FaultStatus) & 0xff00, "Precise data BusFault with valid address");
                    Equal(target, Read(FaultAddress), "BFAR points to the phrase being programmed");
                    Equal(0, Read(InterruptState) & 0x1ff, "The BusFault handler returns to thread mode");
                    Equal(firstWord, (uint)cpu.GetRegister(1).RawValue, "The faulting load retries after DONE");
                    Equal(Idle | Done | AccessError, (uint)cpu.GetRegister(4).RawValue, "ACCERR survives the successful retry");
                    CheckFlashErrorLine(Idle | Done, false, "Guest W1C clears only ACCERR");
                    Equal(firstTail, (uint)cpu.GetRegister(2).RawValue, "The next guest load reads the committed tail after W1C");
                    return;
                }
                CheckFlashErrorLine(Idle | AccessError | Done, true, "The rejected store leaves ACCERR latched at completion");
                Equal(firstWord, Read(first), "The original program commits its first word");
                Equal(firstTail, Read(first + 4), "The original program commits its second word");
                Equal(savedWord, Read(second), "The busy store preserves the previous phrase");
                Equal(savedTail, Read(second + 4), "The busy store preserves the previous phrase tail");

                // W1C leaves the staging buffer alone. A retained word would reject this new address.
                Write(Status, AccessError | Done);
                CheckFlashErrorLine(Idle, false, "W1C acknowledges the collision");
                Write(retry, retryWord);
                Write(retry + 4, uint.MaxValue);
                CheckFlashErrorLine(Idle, false, "The rejected store left no staged word");
                Launch(0x03);
                RunFor(45);
                CheckStatusAndWord(Idle | Done, retry, retryWord, "A fresh phrase programs after the busy store");
            }

            public void CheckGuestLaunchTimestamp()
            {
                LoadSyntheticPFlash();
                foreach(var useBoundary in new[] { true, false })
                {
                    foreach(var (address, bank) in new[] { (DFlashStart, "DFlash"), (PFlashUpper, "PFlash") })
                    {
                        RunTrial(useBoundary ? address : address + FlashPhraseBytes, bank, useBoundary);
                    }
                    var mirrorTarget = PFlashUpper + (useBoundary ? 2u : 3u) * FlashPhraseBytes;
                    RunTrial(mirrorTarget, "PFlash via mirrored CMD", useBoundary, MirrorOffset);
                }

                void RunTrial(uint address, string bank, bool useBoundary, ulong commandWindow = 0)
                {
                    const uint firstWord = 0x02c3ac45, secondWord = 0x0bed5348;
                    const uint cpuMips = 10, instructionsBeforeCommand = 41;
                    const ulong programNanoseconds = 45_000;
                    var lastPrefixInstruction = useBoundary ? "b.n launch_command" : "nop";
                    var emulation = EmulationManager.Instance.CurrentEmulation;
                    machine.Reset();
                    cpu.IsHalted = true;
                    PrepareCPU();
                    cpu.PerformanceInMips = cpuMips;
                    Write(Control, Read(Control) | Done); // Enable the command completion IRQ.
                    Equal(Idle, Read(Status), $"{bank} EFM is idle before the guest CMD store");
                    Equal(uint.MaxValue, Read(address), $"{bank} destination starts erased");
                    Write(address, firstWord);
                    Write(address + 4, secondWord);

                    cpu.AssembleBlock(Code, $@"
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r1, #0x73f5
movt r1, #0xfd95
movs r2, #2
.rept {instructionsBeforeCommand - 7}
nop
.endr
str r1, [r0, #0x200]
{lastPrefixInstruction}
launch_command:
str r2, [r0, #{Command - Control + commandWindow}]
wfi
b .");

                    ulong? enteredAt = null, doneAt = null, entryCount = null;
                    uint? doneStatus = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong __)
                    {
                        cpu.SyncTime();
                        enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                        entryCount ??= cpu.ExecutedInstructions;
                    }
                    void RecordDone(bool asserted)
                    {
                        if(asserted && !doneAt.HasValue)
                        {
                            doneAt = machine.ClockSource.CurrentValue.Ticks;
                            doneStatus = Read(Status);
                        }
                    }

                    cpu.AddHook(Code, RecordEntry);
                    efm.IRQ.AddStateChangedHook(RecordDone);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(20);
                        cpu.IsHalted = true;
                        if(!enteredAt.HasValue)
                        {
                            throw new RecoverableException($"The guest never entered the {bank} programming routine");
                        }
                        Equal(2, Read(Command), $"The guest launched the {bank} phrase program");
                        // The CMD store remaps flash and ends the block. Its MMIO prefix is already retired.
                        var retired = cpu.ExecutedInstructions - entryCount.Value;
                        if(retired != instructionsBeforeCommand + 2)
                        {
                            throw new RecoverableException(
                                $"{bank} must retire the prefix, CMD store and WFI exactly once, expected {instructionsBeforeCommand + 2}, got {retired}");
                        }

                        var expectedDelay = 1000 * instructionsBeforeCommand / cpuMips + programNanoseconds;
                        var deadline = enteredAt.Value + expectedDelay;
                        emulation.RunFor(TimeInterval.FromNanoseconds(deadline - 1 - machine.ClockSource.CurrentValue.Ticks));
                        var statusBeforeDeadline = Read(Status);
                        var irqBeforeDeadline = efm.IRQ.IsSet;
                        emulation.RunFor(TimeInterval.FromNanoseconds(1));

                        var doneDelay = doneAt - enteredAt;
                        if(doneDelay != expectedDelay)
                        {
                            throw new RecoverableException(
                                $"{bank} DONE follows the guest CMD instruction, expected {expectedDelay} ns after entry, got {doneDelay} ns");
                        }
                        Equal(0, statusBeforeDeadline, $"{bank} remains busy one nanosecond before the deadline");
                        Equal(0, irqBeforeDeadline ? 1u : 0u, $"{bank} completion IRQ waits for the deadline");
                        Equal(Idle | Done, doneStatus.GetValueOrDefault(), $"{bank} reports IDLE and DONE at the IRQ");
                        Equal(firstWord, Read(address), $"{bank} commits the first phrase word");
                        Equal(secondWord, Read(address + 4), $"{bank} commits the second phrase word");
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        efm.IRQ.RemoveStateChangedHook(RecordDone);
                        cpu.RemoveHook(Code, RecordEntry);
                    }
                }
            }

            public void CheckGuestDoneAcknowledgement()
            {
                CheckGuestDoneAcknowledgement(DFlashStart, useBoundary: true);
                CheckGuestDoneAcknowledgement(DFlashStart + 2 * FlashPhraseBytes, useBoundary: false);
                CheckGuestDoneAcknowledgement(DFlashStart + 4 * FlashPhraseBytes, useBoundary: false, statusAddress: Status + MirrorOffset);
                CheckGuestDoneInterruptMask(DFlashStart + 6 * FlashPhraseBytes);
            }

            private void CheckGuestDoneAcknowledgement(uint firstAddress, bool useBoundary, ulong statusAddress = Status)
            {
                var secondAddress = firstAddress + FlashPhraseBytes;
                const uint firstWord = 0x3156af42, firstTail = 0x5107eab2, secondWord = 0x4ea56c1d;
                const uint cpuMips = 10, instructionsBeforeClear = 41;
                var lastPrefixInstruction = useBoundary ? "b.n clear_done" : "nop";
                machine.Reset();
                cpu.IsHalted = true;
                PrepareCPU();
                cpu.PerformanceInMips = cpuMips;
                Write(Control, Read(Control) | Done);
                ProgramWord(firstAddress, firstWord, firstTail);
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "The completed flash program leaves DONEIE's interrupt asserted");

                cpu.AssembleBlock(Code, $@"
cpsid i
movw r0, #{statusAddress & 0xffff}
movt r0, #{statusAddress >> 16}
movs r1, #{Done}
.rept {instructionsBeforeClear - 6}
nop
.endr
ldr r2, [r0]
{lastPrefixInstruction}
clear_done:
str r1, [r0]
nop
ldr r3, [r0]
wfi
b .");

                ulong? enteredAt = null, clearedAt = null;
                var reads = new List<ulong>();
                var fallingEdges = 0u;
                var risingEdges = 0u;
                cpu.AddHook(Code, RecordEntry);
                bus.SetHookAfterPeripheralRead<uint>(efm, RecordStatus);
                efm.IRQ.AddStateChangedHook(RecordCompletion);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20);
                    cpu.IsHalted = true;
                    Equal(1, fallingEdges, "The guest acknowledges the completed command once");
                    var expectedDelay = 1000 * instructionsBeforeClear / cpuMips;
                    var actualDelay = clearedAt - enteredAt;
                    if(actualDelay != expectedDelay)
                    {
                        throw new RecoverableException(
                            $"EFM DONE IRQ clears at the guest STS store, expected {expectedDelay} ns from entry, got {actualDelay} ns");
                    }
                    const uint readSpacing = 2 * 1000 / cpuMips;
                    if(reads.Count != 2 || reads[0] != expectedDelay - readSpacing || reads[1] != expectedDelay + readSpacing)
                    {
                        throw new RecoverableException(
                            $"STS loads at 0x{statusAddress:x} must bracket W1C by {readSpacing} ns, got {string.Join(", ", reads)} ns");
                    }
                    Equal(Idle | Done, (uint)cpu.GetRegister(2).RawValue, "The guest sees DONE before W1C");
                    Equal(Idle, (uint)cpu.GetRegister(3).RawValue, "The guest sees only IDLE after W1C");
                    Equal(Idle, Read(Status), "Clearing DONE preserves IDLE and clears only the completion flag");
                    Equal(firstWord, Read(firstAddress), "Acknowledgement preserves the programmed word");
                    Equal(firstTail, Read(firstAddress + 4), "Acknowledgement preserves the second word of the phrase");

                    Write(secondAddress, secondWord);
                    Write(secondAddress + 4, uint.MaxValue);
                    Launch(0x02);
                    RunFor(44);
                    Equal(0, risingEdges, "The next flash operation leaves the acknowledgement in force while busy");
                    RunFor(1);
                    Equal(1, risingEdges, "The next flash operation raises a single fresh completion IRQ");
                    Equal(1, fallingEdges, "The IRQ remains asserted until the next acknowledgement");
                    Equal(Idle | Done, Read(Status), "The next command publishes a new DONE flag");
                    Equal(secondWord, Read(secondAddress), "The next command commits its own flash data");
                }
                finally
                {
                    cpu.IsHalted = true;
                    efm.IRQ.RemoveStateChangedHook(RecordCompletion);
                    bus.SetHookAfterPeripheralRead<uint>(efm, null);
                    cpu.RemoveHook(Code, RecordEntry);
                }

                uint RecordStatus(uint value, long offset)
                {
                    if(offset == (long)(Status - Control))
                    {
                        reads.Add(machine.ClockSource.CurrentValue.Ticks - enteredAt.Value);
                    }
                    return value;
                }

                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordCompletion(bool asserted)
                {
                    if(asserted)
                    {
                        risingEdges++;
                    }
                    else
                    {
                        fallingEdges++;
                        clearedAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }
            }

            private void CheckGuestDoneInterruptMask(uint address)
            {
                const uint firstWord = 0x4c7162a3, secondWord = 0x209b57ef;
                const uint cpuMips = 10, instructionsBeforeMask = 41, instructionsBetweenStores = 19;
                machine.Reset();
                cpu.IsHalted = true;
                PrepareCPU();
                cpu.PerformanceInMips = cpuMips;
                var maskedControl = Read(Control) & ~Done;
                Write(Control, maskedControl | Done);
                ProgramWord(address, firstWord, secondWord);
                Equal(Idle | Done, Read(Status), "The flash command completed before the guest changes DONEIE");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "DONEIE exposes the pending completion interrupt");

                cpu.AssembleBlock(Code, $@"
cpsid i
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r1, #{maskedControl & 0xffff}
movt r1, #{maskedControl >> 16}
orr r2, r1, #{Done}
.rept {instructionsBeforeMask - 6}
nop
.endr
str r1, [r0]
.rept {instructionsBetweenStores - 1}
nop
.endr
str r2, [r0]
wfi
b .");

                ulong? enteredAt = null;
                var edges = new List<(bool Asserted, ulong Timestamp)>();
                cpu.AddHook(Code, RecordEntry);
                efm.IRQ.AddStateChangedHook(RecordEdge);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20);
                    cpu.IsHalted = true;
                    Equal(2, (uint)edges.Count, "Masking and unmasking DONEIE each drive one IRQ edge");
                    Equal(0, edges[0].Asserted ? 1u : 0u, "Masking DONEIE lowers the completion IRQ");
                    Equal(1, edges[1].Asserted ? 1u : 0u, "Unmasking DONEIE raises the pending completion IRQ");
                    var maskedDelay = edges[0].Timestamp - enteredAt;
                    var unmaskedDelay = edges[1].Timestamp - enteredAt;
                    var expectedMask = 1000 * instructionsBeforeMask / cpuMips;
                    var expectedUnmask = 1000 * (instructionsBeforeMask + instructionsBetweenStores) / cpuMips;
                    if(maskedDelay != expectedMask || unmaskedDelay != expectedUnmask)
                    {
                        throw new RecoverableException(
                            $"EFM IRQ follows guest CTRL.DONEIE stores, expected {expectedMask}/{expectedUnmask} ns from entry, got {maskedDelay}/{unmaskedDelay} ns");
                    }
                    Equal(Idle | Done, Read(Status), "Changing DONEIE preserves the completion flag");
                    Equal(maskedControl | Done, Read(Control), "The guest restores DONEIE without changing other fields");
                    Equal(firstWord, Read(address), "Changing DONEIE preserves the programmed word");
                    Equal(secondWord, Read(address + 4), "Changing DONEIE preserves the second word of the phrase");
                }
                finally
                {
                    cpu.IsHalted = true;
                    efm.IRQ.RemoveStateChangedHook(RecordEdge);
                    cpu.RemoveHook(Code, RecordEntry);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordEdge(bool asserted) => edges.Add((asserted, machine.ClockSource.CurrentValue.Ticks));
            }

            private void CheckGuestDeadline(uint start)
            {
                const uint data = 0x02c3ac45, quantum = 250;
                EmulationManager.Instance.CurrentEmulation.MasterTimeSource.Quantum = TimeInterval.FromMicroseconds(quantum);
                var cases = new[]
                {
                    (start, 20u, false, false), (start + 16, 60u, true, false),
                    (start + 32, 20u, false, true), (start + 48, 60u, true, true),
                };
                foreach(var (address, delayMicroseconds, acceptsSecond, straightLine) in cases)
                {
                    machine.Reset();
                    PrepareCPU();
                    cpu.PerformanceInMips = straightLine ? 4u : 100u;
                    var instructions = delayMicroseconds * cpu.PerformanceInMips;
                    var delay = straightLine ? string.Concat(Enumerable.Repeat("nop\n", (int)instructions))
                        : $"movw r3, #{instructions / 2}\ndelay:\nsubs r3, r3, #1\nbne delay";
                    cpu.AssembleBlock(Code, $@"
ldr r4, ={Control}
ldr r5, ={address}
ldr r6, =0xfd9573f5
ldr r0, ={data}
movs r1, #0
mvns r1, r1
movs r2, #2
str r0, [r5]
str r1, [r5, #4]
str r6, [r4, #0x200]
str r2, [r4, #8]
{delay}
str r0, [r5, #8]
str r1, [r5, #12]
str r6, [r4, #0x200]
str r2, [r4, #8]
b .
");
                    cpu.IsHalted = false;
                    RunFor(quantum);
                    cpu.IsHalted = true;
                    var description = $"Guest attempted second program after {delayMicroseconds} us (straight line: {straightLine}, PC={cpu.PC})";
                    CheckStatusAndWord(Idle | Done | (acceptsSecond ? 0 : AccessError), address, data, description);
                    Equal(acceptsSecond ? data : uint.MaxValue, Read(address + 8), $"{description}: second flash word");
                }
            }

            public void CheckFlashReload(string directory)
            {
                CheckImageReload(directory, "PFlash", 0, 2 * BankBytes,
                    (path, persistent) => efm.LoadProgramFlash(path, persistent: persistent));
                CheckImageReload(directory, "DFlash", DFlashStart, 0x40000, efm.LoadDataFlash);
                CheckDirectFlashBounds();
                CheckBootBankReload(directory);
                CheckPFlashReloadKeepsBootSwap(directory);
            }

            private void CheckDirectFlashBounds()
            {
                var program = (YuntuProgramFlash)machine["sysbus.programFlash"];
                var data = (YuntuDataFlash)machine["sysbus.dataFlash"];
                var bytes = new byte[FlashPhraseBytes];
                Write(Status, Done);
                ExpectAddressError(() => data.WriteDoubleWord(data.Size, 0), "DFlash write past the end");
                ExpectAddressError(() => data.WriteDoubleWord(-4, 0), "DFlash write below the base");
                ExpectAddressError(() => program.WriteDoubleWord(program.Size, 0), "PFlash write past the end");
                ExpectAddressError(() => program.WriteQuadWord(program.Size - 4, 0), "PFlash phrase crossing into DFlash");
                ExpectAddressError(() => data.WriteQuadWord(data.Size - 4, 0), "DFlash phrase crossing the end");
                ExpectAddressError(() => program.WriteBytes(program.Size - 4, bytes, 0, bytes.Length), "PFlash bulk write crossing into DFlash");
                ExpectAddressError(() => data.ReadBytes(data.Size - 4, bytes.Length), "DFlash bulk read crossing the end");

                Equal(uint.MaxValue, program.ReadDoubleWord(program.Size - 4), "the last PFlash word is unchanged");
                Equal(uint.MaxValue, data.ReadDoubleWord(0), "the first DFlash word is unchanged");
                Equal(uint.MaxValue, data.ReadDoubleWord(data.Size - 4), "the last DFlash word is unchanged");
                // No reset or staging clear separates the rejected accesses from these valid phrases.
                ProgramWord((uint)program.Size - FlashPhraseBytes, 0x12345678, 0x9abcdef0);
                ProgramWord(DFlashStart + (uint)data.Size - FlashPhraseBytes, 0xa5a55a5a, 0x13579bdf);

                void ExpectAddressError(Action access, string description)
                {
                    try
                    {
                        access();
                    }
                    catch(BusAccessException error) when(error.Error == BusAccessError.AddressError)
                    {
                        Equal(Idle, Read(Status), $"{description} preserves the idle EFM status");
                        return;
                    }
                    throw new RecoverableException($"{description} succeeded outside the flash window");
                }
            }

            public void CheckProgramProfile(string directory)
            {
                const uint vectorA = 0x101, vectorB = 0x201, word = 0x76cb0251;
                var original = Path.Combine(directory, "original.bin");
                var marker = Path.Combine(directory, "original-bank");
                var originalData = Path.Combine(directory, "original-data.bin");
                var other = Path.Combine(directory, "replacement.bin");
                var otherMarker = Path.Combine(directory, "replacement-bank");
                var otherData = Path.Combine(directory, "replacement-data.bin");
                var truncated = Path.Combine(directory, "truncated.bin");
                var invalid = Path.Combine(directory, "invalid-bank");
                var image = CreateErasedPFlash();
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)ResetVector), vectorA);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(BankBytes + (int)ResetVector), vectorB);
                File.WriteAllBytes(original, image);
                File.WriteAllBytes(other, image);
                File.WriteAllText(marker, "B");
                File.WriteAllText(otherMarker, "B");
                File.WriteAllBytes(truncated, new byte[] { 0x5a });
                File.WriteAllText(invalid, "BA");
                var data = new byte[0x40000];
                Array.Fill(data, byte.MaxValue);
                File.WriteAllBytes(originalData, data);
                File.WriteAllBytes(otherData, data);

                efm.LoadFlashProfile(original, originalData, marker);
                CheckBankB("automatic selection");
                Reject(other, invalid, "A", "malformed marker despite an explicit override");
                Reject(truncated, otherMarker, "auto", "truncated PFlash");
                Reject(other, otherMarker, "C", "invalid override");

                // With B mapped at zero, writes to the upper window must reach physical bank A.
                ProgramWord(PFlashUpper + BankProbeOffset, word);
                Equal(1, File.ReadAllBytes(other).SequenceEqual(image) ? 1u : 0u, "replacement image remains untouched");
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)BankProbeOffset), word);
                Equal(1, File.ReadAllBytes(original).SequenceEqual(image) ? 1u : 0u, "failed loads preserve the original PFlash backing");
                Write(Status, Done);
                Launch(BootSwap);
                Equal(BootInfo, Read(Status), "B-to-A swap is in progress");
                try
                {
                    efm.LoadProgramFlashProfile(other, otherMarker);
                    throw new RecoverableException("EFM replaced the profile during BOOT_SWAP");
                }
                catch(InvalidOperationException)
                {
                    Equal(BootInfo, Read(Status), "the rejected profile leaves BOOT_SWAP running");
                }
                RunFor(16_000);
                Equal(Idle | Done | BootInfo, Read(Status), "B remains mapped until reset");
                Equal('A', File.ReadAllBytes(marker)[0], "BOOT_SWAP still updates the original marker");
                Equal('B', File.ReadAllBytes(otherMarker)[0], "BOOT_SWAP leaves the replacement marker untouched");
                Write(Status, Done);
                Reject(truncated, otherMarker, "auto", "truncated PFlash after BOOT_SWAP");
                try
                {
                    efm.LoadFlashProfile(other, truncated, otherMarker);
                    throw new RecoverableException("EFM accepted a profile with a truncated DFlash");
                }
                catch(ArgumentException)
                {
                    CheckBankB("truncated DFlash after BOOT_SWAP");
                    Equal(word, Read(PFlashUpper + BankProbeOffset), "failed DFlash load preserves the original PFlash");
                    Equal('A', File.ReadAllBytes(marker)[0], "failed DFlash load preserves the committed selection");
                    Equal('B', File.ReadAllBytes(otherMarker)[0], "failed DFlash load leaves the replacement marker untouched");
                }
                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle, Read(Status), "a failed profile load preserves the committed bank for reset");
                Equal(word, Read(BankProbeOffset), "the programmed phrase is now in the lower window");

                var staleData = File.ReadAllBytes(originalData);
                Write(PersistentDFlash, PersistentDFlashWord);
                try
                {
                    efm.LoadFlashProfile(other, otherData, otherMarker);
                    throw new RecoverableException("EFM replaced the profile with a DFlash word staged");
                }
                catch(InvalidOperationException)
                {
                    Equal(Idle, Read(Status), "staged DFlash keeps the original bank A mapped");
                    Equal(word, Read(BankProbeOffset), "staged DFlash keeps the original PFlash");
                }
                Write(PersistentDFlash + 4, uint.MaxValue);
                Launch(0x03);
                RunFor(45);
                CheckStatusAndWord(Idle | Done, PersistentDFlash, PersistentDFlashWord, "original DFlash phrase completes");
                Write(Status, Done);

                efm.LoadFlashProfile(other, otherData, otherMarker, "A");
                Equal(Idle, Read(Status), "the explicit bank overrides the persisted selection");
                Equal(vectorA, Read(ResetVector), "the explicit bank A vector is active");
                Equal(vectorB, Read(PFlashUpper + ResetVector), "bank B is now in the upper window");
                Equal(uint.MaxValue, Read(BankProbeOffset), "the replacement image is mapped");
                Equal('B', File.ReadAllBytes(otherMarker)[0], "an explicit selection does not change the saved bank");
                Equal(uint.MaxValue, Read(PersistentDFlash), "the replacement DFlash is mapped");
                ProgramWord(PersistentDFlash, word);
                CheckData(originalData, PersistentDFlashWord);
                CheckData(otherData, word);
                Write(Status, Done);

                Launch(BootSwap);
                RunFor(45);
                Equal(Idle | Done, Read(Status), "the replacement profile commits B while A remains mapped");
                Equal('A', File.ReadAllBytes(marker)[0], "the replacement swap leaves the original selection untouched");
                efm.LoadFlashProfile(original, originalData, marker);
                Equal(word, Read(BankProbeOffset), "reopening the original profile restores its bank A");
                Equal(PersistentDFlashWord, Read(PersistentDFlash), "reopening the original profile restores its DFlash");
                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle, Read(Status), "reset cannot apply a pending swap from the previous profile");
                Equal(vectorA, Read(ResetVector), "the reopened profile still boots A after reset");
                Equal(word, Read(BankProbeOffset), "the reopened profile retains its programmed phrase after reset");

                const uint protectionAddress = 0x10030010;
                var customer = Path.Combine(directory, "customer-nvr.bin");
                var stale = original + ".stale";
                File.WriteAllBytes(stale, image);
                ProgramWord(PFlashUpper + BankProbeOffset, BankBProbeWord);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(BankBytes + (int)BankProbeOffset), BankBProbeWord);
                CheckSwapRecovery(false, "stale PFlash at the profile path", original,
                    () => File.Move(stale, original, overwrite: true));
                CheckSwapRecovery(true, "truncated PFlash", original,
                    () => File.WriteAllBytes(original, image[..BankBytes]));
                foreach(var bankB in new[] { false, true })
                {
                    // Replace the path with the same-size image from before the DFlash phrase was programmed.
                    File.WriteAllBytes(stale, staleData);
                    CheckSwapRecovery(bankB, "stale DFlash at the profile path", originalData,
                        () => File.Move(stale, originalData, overwrite: true));
                }

                // A cold boot must see the same protection mask as the reset after BOOT_SWAP.
                File.WriteAllBytes(customer, Convert.FromHexString("feffffff5a5a5a5a"));
                efm.LoadNvrState(customer, protectionAddress);
                File.WriteAllBytes(stale, Convert.FromHexString("ffffffffffffffff"));
                CheckSwapRecovery(false, "stale customer NVR", customer,
                    () => File.Move(stale, customer, overwrite: true));
                Equal(~1u, Read(Protection), "reset after retry retains the PFlash1 protection mask");

                void CheckSwapRecovery(bool startsInBankB, string damage, string path, Action damageProfile)
                {
                    var duration = startsInBankB ? 16_000ul : 45ul;
                    var bootInfo = startsInBankB ? BootInfo : 0u;
                    var targetWord = startsInBankB ? word : BankBProbeWord;
                    var backup = path == original ? image : File.ReadAllBytes(path);
                    Write(Status, Done);
                    Launch(BootSwap);
                    RunFor(duration - 1);
                    Equal(bootInfo, Read(Status), $"BOOT_SWAP is busy before {damage}");
                    damageProfile();
                    RunFor(1);
                    CheckStatusAndWord(Idle | Done | Fail | bootInfo, PFlashUpper + BankProbeOffset, targetWord,
                        $"BOOT_SWAP rejects {damage} and preserves the live target bank");
                    machine.Reset();
                    cpu.IsHalted = true;
                    CheckStatusAndWord(Idle | bootInfo, ResetVector, startsInBankB ? vectorB : vectorA,
                        $"{damage} leaves the original bank mapped after reset");
                    Equal(startsInBankB ? 'B' : 'A', File.ReadAllBytes(marker)[0], $"{damage} preserves the boot marker");
                    Equal(PersistentDFlashWord, Read(PersistentDFlash), $"{damage} preserves the live DFlash phrase");

                    File.WriteAllBytes(path, backup);
                    efm.LoadFlashProfile(original, originalData, marker);
                    if(path == customer) efm.LoadNvrState(customer, protectionAddress);
                    Launch(BootSwap);
                    RunFor(duration);
                    Equal(Idle | Done | bootInfo, Read(Status), $"BOOT_SWAP succeeds after repairing {damage}");
                    Equal(startsInBankB ? 'A' : 'B', File.ReadAllBytes(marker)[0], "retry commits the target bank");
                    machine.Reset();
                    cpu.IsHalted = true;
                    CheckStatusAndWord(Idle | (bootInfo ^ BootInfo), BankProbeOffset, targetWord, "retry activates the target on reset");
                    efm.LoadFlashProfile(original, originalData, marker);
                    CheckStatusAndWord(Idle | (bootInfo ^ BootInfo), BankProbeOffset, targetWord, "reopening selects the same updated bank");
                    Equal(PersistentDFlashWord, Read(PersistentDFlash), "reopening restores the committed DFlash phrase");
                }

                void CheckData(string path, uint expected)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan((int)(PersistentDFlash - DFlashStart)), expected);
                    Equal(1, File.ReadAllBytes(path).SequenceEqual(data) ? 1u : 0u, $"DFlash contents of {path}");
                }

                void CheckBankB(string description)
                {
                    Equal(Idle | BootInfo, Read(Status), description);
                    Equal(vectorB, Read(ResetVector), $"{description}: active vector");
                    Equal(vectorA, Read(PFlashUpper + ResetVector), $"{description}: inactive vector");
                }

                void Reject(string path, string bankPath, string bank, string description)
                {
                    try
                    {
                        efm.LoadFlashProfile(path, otherData, bankPath, bank);
                    }
                    catch(ArgumentException)
                    {
                        CheckBankB(description);
                        return;
                    }
                    throw new RecoverableException($"EFM accepted a profile with {description}");
                }
            }

            private void CheckBootBankReload(string directory)
            {
                var original = Path.Combine(directory, "original-boot-bank");
                var replacement = Path.Combine(directory, "replacement-boot-bank");
                var invalid = Path.Combine(directory, "invalid-boot-bank");
                File.WriteAllText(original, "A");
                File.WriteAllText(replacement, "A");
                var detached = invalid + ".old";
                foreach(var damagedMarker in new[] { "AB", "C", "A" })
                {
                    File.WriteAllText(invalid, "A");
                    efm.LoadBootBankState(invalid);
                    Write(Status, Done);
                    Launch(BootSwap);
                    RunFor(30);
                    Equal(0, Read(Status), "BOOT_SWAP is busy before the marker changes");
                    if(damagedMarker == "A")
                    {
                        // Replace the directory entry with a valid but separate marker.
                        File.Move(invalid, detached);
                        File.Copy(original, invalid);
                    }
                    else
                    {
                        File.WriteAllText(invalid, damagedMarker);
                    }
                    RunFor(15);
                    Equal(Idle | Done | Fail, Read(Status), $"BOOT_SWAP rejects marker {damagedMarker} during programming");
                    machine.Reset();
                    cpu.IsHalted = true;
                    Equal(Idle, Read(Status), "a failed BOOT_SWAP leaves bank A mapped after reset");
                    Equal(1, File.ReadAllText(invalid) == damagedMarker ? 1u : 0u,
                        $"the failed swap and reset preserve marker {damagedMarker}");
                }
                Equal('A', File.ReadAllBytes(detached)[0], "a failed swap preserves the detached marker");

                efm.LoadBootBankState(original);
                Write(Status, Done);
                Launch(BootSwap);
                RunFor(30);
                Equal(0, Read(Status), "A-to-B swap is busy before reloading its boot-bank file");
                var blocked = false;
                try
                {
                    efm.LoadBootBankState(replacement);
                }
                catch(InvalidOperationException)
                {
                    blocked = true;
                }
                RunFor(15);
                Equal(Idle | Done, Read(Status), "the current swap completes before reset");
                Equal('B', File.ReadAllBytes(original)[0], "swap writes the boot-bank file associated with the command");
                Equal('A', File.ReadAllBytes(replacement)[0], "the replacement boot-bank file is untouched");
                Equal(1, blocked ? 1u : 0u, "boot-bank reload is rejected during a swap");

                try
                {
                    efm.LoadBootBankState(replacement);
                    throw new RecoverableException("EFM accepted bank A while bank B was pending for reset");
                }
                catch(InvalidOperationException)
                {
                    Equal('B', File.ReadAllBytes(original)[0], "rejected reload preserves the committed bank");
                    Equal('A', File.ReadAllBytes(replacement)[0], "rejected reload preserves the conflicting marker");
                }

                foreach(var value in new[] { "", "BA", "C" })
                {
                    File.WriteAllText(invalid, value);
                    var rejected = false;
                    try
                    {
                        efm.LoadBootBankState(invalid);
                    }
                    catch(ArgumentException)
                    {
                        rejected = true;
                    }
                    Equal(1, rejected ? 1u : 0u, "a boot-bank file must contain exactly A or B");
                }

                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle | BootInfo, Read(Status), "reset uses bank B selected by the completed swap");
                Launch(BootSwap);
                RunFor(16_000);
                Equal(Idle | Done | BootInfo, Read(Status), "B-to-A swap completes with the original boot-bank file still open");
                Equal('A', File.ReadAllBytes(original)[0], "invalid reloads leave the previous boot-bank file attached");
                efm.LoadBootBankState(replacement);
                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle, Read(Status), "a matching replacement preserves the pending selection of bank A");
                Launch(BootSwap);
                RunFor(45);
                Equal(Idle | Done, Read(Status), "the next A-to-B swap completes before reset");
                Equal('B', File.ReadAllBytes(replacement)[0], "the next swap updates the replacement marker");
                Equal('A', File.ReadAllBytes(original)[0], "the original marker is no longer attached");
            }

            public void CheckPFlashReloadKeepsBootSwap(string directory)
            {
                const uint bankAVector = 0x101, bankBVector = 0x201;
                machine.Reset();
                cpu.IsHalted = true;
                var original = Path.Combine(directory, "boot-swap-pflash.bin");
                var reload = Path.Combine(directory, "boot-swap-pflash-reload.bin");
                var bootBank = Path.Combine(directory, "boot-swap-bank");
                var image = new byte[2 * BankBytes];
                Array.Fill(image, byte.MaxValue);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)ResetVector), bankAVector);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(BankBytes + (int)ResetVector), bankBVector);
                File.WriteAllBytes(original, image);
                File.WriteAllBytes(reload, image);
                File.WriteAllText(bootBank, "B");
                efm.LoadProgramFlash(original, remapped: true, persistent: true);
                efm.LoadBootBankState(bootBank);

                Equal(Idle | BootInfo, Read(Status), "the profile starts with bank B mapped");
                CheckVectors(bankBVector, bankAVector, "Initially mapped banks");
                Launch(BootSwap);
                RunFor(16_000);
                Equal(Idle | Done | BootInfo, Read(Status), "the B-to-A swap completes while B is still mapped");
                Equal('A', File.ReadAllBytes(bootBank)[0], "the completed swap persists bank A before the reset");

                efm.LoadProgramFlash(reload, remapped: true, persistent: true);
                Equal(Idle | Done | BootInfo, Read(Status), "reloading the same PFlash mapping keeps bank B active");
                CheckVectors(bankBVector, bankAVector, "Reloaded banks before reset");
                Equal('A', File.ReadAllBytes(bootBank)[0], "the PFlash reload preserves the saved selection of bank A");

                // Inspect the pending mapping, then restore the live mapping before reset.
                efm.LoadProgramFlash(original, remapped: false, persistent: true);
                CheckVectors(bankAVector, bankBVector, "Temporarily mapped bank A");
                efm.LoadProgramFlash(reload, remapped: true, persistent: true);
                CheckVectors(bankBVector, bankAVector, "Restored bank B before reset");

                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle, Read(Status), "reset applies bank A committed before the PFlash reload");
                CheckVectors(bankAVector, bankBVector, "Reloaded banks after reset");
                Equal('A', File.ReadAllBytes(bootBank)[0], "reset leaves the saved selection on bank A");
                efm.LoadProgramFlash(original, remapped: true);
                machine.Reset();
                cpu.IsHalted = true;
                Equal(Idle | BootInfo, Read(Status), "the completed swap is consumed by exactly one reset");
                CheckVectors(bankBVector, bankAVector, "Explicit mapping after the swap was applied");
                Equal('A', File.ReadAllBytes(bootBank)[0], "an explicit mapping does not overwrite Boot NVR");
                Equal(1, File.ReadAllBytes(original).SequenceEqual(image) && File.ReadAllBytes(reload).SequenceEqual(image) ? 1u : 0u,
                    "the swap and the reset preserve both physical PFlash images");

                void CheckVectors(uint active, uint inactive, string description)
                {
                    Equal(active, Read(ResetVector), $"{description}: active reset vector");
                    Equal(inactive, Read(PFlashUpper + ResetVector), $"{description}: inactive reset vector");
                }
            }

            private void CheckImageReload(string directory, string array, uint start, int size, Action<string, bool> load)
            {
                const int offset = 0x100;
                const uint word = 0x76cb0251, marker = 0x86153ad2;
                var original = Path.Combine(directory, $"original-{array}.bin");
                var replacement = Path.Combine(directory, $"replacement-{array}.bin");
                var invalid = Path.Combine(directory, $"truncated-{array}.bin");
                var clean = new byte[size];
                Array.Fill(clean, byte.MaxValue);
                var expected = (byte[])clean.Clone();
                var truncated = new byte[] { 0x5a };
                BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(offset + 8), marker);
                File.WriteAllBytes(original, expected);
                File.WriteAllBytes(replacement, clean);
                File.WriteAllBytes(invalid, clean);
                load(invalid, true);
                var target = start + offset;
                Write(Status, Done);
                Write(target, word);
                Write(target + 4, marker);
                Launch(0x02);
                Equal(0, Read(Status), $"{array} program starts with an intact backing file");
                File.WriteAllBytes(invalid, truncated);
                RunFor(100);
                CheckStatusAndWord(Idle | Done | Fail, target, uint.MaxValue, $"{array} backing truncated during programming");
                Equal(uint.MaxValue, Read(target + 4), $"{array} failed program preserves the entire phrase");
                Write(Status, Done | Fail);
                load(original, true);
                Equal(marker, Read(target + 8), $"{array} accepts a valid image after the backing failure");
                var idleStatus = Read(Status);
                var invalidRejected = false;
                try
                {
                    load(invalid, true);
                }
                catch(ArgumentException error) when(error.ParamName == "path")
                {
                    invalidRejected = true;
                }
                Equal(1, invalidRejected ? 1u : 0u, $"{array} rejected the truncated image while idle");
                Equal(idleStatus, Read(Status), $"{array} status survives an invalid reload");
                Equal(marker, Read(target + 8), $"{array} loaded contents survive an invalid reload");

                Write(Status, Done);
                if(start == DFlashStart)
                {
                    // The second buffered word belongs to DFlash even though this pair cannot be programmed.
                    Write(DFlashStart - sizeof(uint), word);
                    load(original, false);
                    Write(DFlashStart, marker);
                    ExpectReloadBlocked("with the second buffered word in DFlash");
                    Equal(marker, Read(target + 8), "The rejected reload keeps the DFlash contents");
                    Launch(0x02);
                    CheckStatusAndWord(Idle | AccessError, DFlashStart, uint.MaxValue, "Cross-array program");
                    Write(Status, AccessError);
                    load(original, true);
                }
                Write(target, word);
                ExpectReloadBlocked("after staging the first word");
                Write(target + 4, uint.MaxValue);
                ExpectReloadBlocked("after staging the complete phrase");
                Launch(0x02);
                Equal(0, Read(Status), $"{array} program is busy before reloading");
                ExpectReloadBlocked("while busy");

                RunFor(100);
                CheckStatusAndWord(Idle | Done, target, word, $"{array} in-flight command completes");
                Write(target + 16, marker);
                Write(Command, 0);
                load(replacement, false);
                Equal(uint.MaxValue, Read(target), $"{array} CMD=0 releases the staged address for reload");

                var otherTarget = (start == 0 ? DFlashStart : 0u) + offset + 16;
                Write(otherTarget, word);
                load(original, false);
                Equal(marker, Read(target + 8), $"{array} accepts reload while the other array is staged");
                Write(otherTarget + 4, uint.MaxValue);
                Launch(0x02);
                RunFor(100);
                CheckStatusAndWord(Idle | Done, otherTarget, word, $"{array} reload preserves the other array's staged word");
                if(!File.ReadAllBytes(replacement).SequenceEqual(clean))
                {
                    throw new RecoverableException($"{array} command changed the replacement file");
                }
                if(!File.ReadAllBytes(invalid).SequenceEqual(truncated))
                {
                    throw new RecoverableException($"{array} command changed the truncated file");
                }
                BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(offset), word);
                if(!File.ReadAllBytes(original).SequenceEqual(expected))
                {
                    throw new RecoverableException($"{array} command did not persist in the original file");
                }

                void ExpectReloadBlocked(string phase)
                {
                    try
                    {
                        load(replacement, true);
                    }
                    catch(InvalidOperationException)
                    {
                        return;
                    }
                    throw new RecoverableException($"{array} accepted a reload {phase}");
                }
            }

            private void CheckProtectedCommand(uint target, uint command, string description)
            {
                var savedData = Read(target);
                Write(Status, Done | Fail | AccessError);
                Write(target, 0);
                if(command < 0x10)
                {
                    Write(target + 4, 0);
                }
                Equal(Idle, Read(Status), $"{description}: staging has no access error");
                Launch(command);
                CheckFlashErrorLine(Idle | AccessError, true, $"{description}: protected launch");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, $"{description}: no completion interrupt");
                Equal(savedData, Read(target), $"{description}: protected target stays readable");
                RunFor(17_000);
                CheckStatusAndWord(Idle | AccessError, target, savedData,
                    $"{description}: no write or completion after nominal latency");
            }

            public void CheckBlankPFlash()
            {
                PrepareCPU();
                Write(Control, Read(Control) | AccessError);
                cpu.AssembleBlock(Code, $@"
ldr r0, ={PFlashUpper}
movs r1, #0x5a
strb r1, [r0]
str r1, [r0]
movs r1, #0xa5
str r1, [r0, #4]
ldmia r0!, {{r2, r3}}
b .");
                cpu.IsHalted = false;
                RunFor(10);
                cpu.IsHalted = true;
                CheckFlashErrorLine(Idle | AccessError, true, "Byte store to blank PFlash");
                Equal(uint.MaxValue, (uint)cpu.GetRegister(2).RawValue, "The staged low word stays erased before CMD");
                Equal(uint.MaxValue, (uint)cpu.GetRegister(3).RawValue, "The staged high word stays erased before CMD");
                Write(Status, AccessError);
                Launch(0x03);
                CheckFlashErrorLine(0, false, "First PFlash program is busy");
                RunFor(45);
                CheckStatusAndWord(Idle | Done, PFlashUpper, 0x5a, "First PFlash program");
                Equal(0xa5, Read(PFlashUpper + 4), "First PFlash program high word");
            }

            public void CheckPFlashProgramming()
            {
                var image = CreateErasedPFlash();
                BinaryPrimitives.WriteUInt32LittleEndian(image, 0x20003000);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)ResetVector), Code | 1);
                image.AsSpan(BankBytes, 0x800).Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(BankBytes + 0x800), 0x76cb0251);
                LoadSyntheticPFlash(image, CheckPFlashExecution);
            }

            private void CheckPFlashExecution()
            {
                ProgramWord(DFlashStart, 0x86153ad2);
                var firstWord = Read(0);
                var neighbor = Read(PFlashUpper + 0x800);
                var dflashWord = Read(DFlashStart);
                Equal(0, Read(PFlashUpper), "Sector starts programmed");
                Equal(0, Read(PFlashUpper + 0x7fc), "Last sector word starts programmed");
                Write(PFlashUpper + 0x7fc, 0);
                Launch(0x11);
                RunFor(15_000);
                Equal(0, Read(Status), "PFlash sector erase busy");
                Equal(firstWord, Read(0), "Other bank stays readable while the sector is busy");
                RunFor(2_000);
                CheckStatusAndWord(0x81, PFlashUpper, uint.MaxValue, "Sector erase completion");
                Equal(uint.MaxValue, Read(PFlashUpper + 0x7fc), "Erase reaches the last sector word");
                Equal(neighbor, Read(PFlashUpper + 0x800), "Erase preserves the following sector");

                PrepareCPU();
                Write(InstructionData, 0x4770202a);
                Write(Results + 0x10, 1);
                cpu.AssembleBlock(Code, @"
ldr r4, =0x40010000
ldr r5, =0x20000500
ldr r6, =0x00080000
wait_request:
ldr r0, [r5, #16]
cmp r0, #0
beq wait_request
movs r0, #0
str r0, [r5, #16]
ldr r0, =0x20000400
ldr r0, [r0]
movs r1, #0x49
str r1, [r4, #4]
str r0, [r6]
movs r1, #0
mvns r1, r1
str r1, [r6, #4]
ldr r0, [r6]
str r0, [r5]
ldr r0, =0xfd9573f5
str r0, [r4, #0x200]
movs r0, #3
str r0, [r4, #8]
ldr r0, [r4, #4]
str r0, [r5, #4]
wait_program:
ldr r0, [r4, #4]
tst r0, #9
beq wait_program
str r0, [r5, #8]
adds r0, r6, #1
blx r0
str r0, [r5, #12]
b wait_request
");
                cpu.IsHalted = false;
                RunFor(1_000);
                CheckProgramResult(0x81, 42, "First PFlash program");
                Equal(uint.MaxValue, Read(Results), "Page buffer is invisible before programming");
                Equal(0, Read(Results + 4), "PFlash program is initially busy");

                Write(InstructionData, 0x47702013);
                Write(Results + 0x10, 1);
                RunFor(1_000);
                CheckProgramResult(0xc1, 42, "Reprogramming before erase preserves the previous instruction");
                Equal(0x4770202a, Read(PFlashUpper), "PFlash word after failed reprogram");

                EraseSector(PFlashUpper);
                Write(Results + 0x10, 1);
                RunFor(1_000);
                CheckProgramResult(0x81, 19, "Reprogramming after erase installs the new instruction");
                Equal(0x47702013, Read(PFlashUpper), "PFlash word after successful reprogram");

                Write(Protection, 0xfffffffe);
                Write(Status, 0x49);
                Write(0x90000, 0);
                Launch(0x13);
                RunFor(17_000);
                CheckStatusAndWord(0x89, PFlashUpper, 0x47702013, "Protected bank erase");
                Equal(neighbor, Read(PFlashUpper + 0x800), "Protected erase preserves the neighboring sector");

                efm.Reset();
                Write(0x90000, 0);
                Launch(0x13);
                RunFor(17_000);
                Equal(0x81, Read(Status), "Unprotected bank erase status");
                if(!bus.ReadBytes(PFlashUpper, BankBytes).All(octet => octet == 0xff))
                {
                    throw new RecoverableException("PFlash bank erase left programmed bytes");
                }
                Equal(firstWord, Read(0), "Bank erase preserves the other PFlash bank");
                Equal(dflashWord, Read(DFlashStart), "Bank erase preserves DFlash");

                Write(PFlashUpper, 0);
                Launch(0x10);
                machine.Reset();
                cpu.VectorTableOffset = Vectors;
                Write(Results + 0x10, 1);
                RunFor(1_000);
                Equal(uint.MaxValue, Read(Results), "Reset discards the staged flash write");
                Equal(0, Read(Results + 4), "PFlash program is busy after reset");
                CheckProgramResult(0x81, 19, "Reset cancels old flash command and permits reprogramming");
            }

            private static byte[] CreateErasedPFlash()
            {
                var image = new byte[2 * BankBytes];
                Array.Fill(image, byte.MaxValue);
                return image;
            }

            private void LoadSyntheticPFlash()
            {
                var image = CreateErasedPFlash();
                BinaryPrimitives.WriteUInt32LittleEndian(image, 0x20003000);
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)ResetVector), Code | 1);
                LoadSyntheticPFlash(image);
            }

            private void LoadSyntheticPFlash(byte[] image, Action check = null)
            {
                // Exercise the same PFlash mapping and write traps as a firmware boot.
                var path = Path.GetTempFileName();
                try
                {
                    File.WriteAllBytes(path, image);
                    efm.LoadProgramFlash(path);
                    if(check != null)
                    {
                        check();
                        if(!File.ReadAllBytes(path).SequenceEqual(image))
                        {
                            throw new RecoverableException("Nonpersistent PFlash programming changed the source image");
                        }
                    }
                }
                finally
                {
                    File.Delete(path);
                }
            }

            public void CheckInstructionCollision(uint target, uint eraseSector)
            {
                LoadSyntheticPFlash();
                ProgramWord(0x7d000, 0x47702013);
                ProgramWord(target, 0x4770202a);
                PrepareFaultHandler();
                cpu.AssembleBlock(Code, $@"
ldr r0, =0x{target + 1:x}
blx r0
ldr r4, =0x20000500
str r0, [r4]
ldr r0, =0x40010000
ldr r1, =0x{eraseSector:x}
movs r3, #0
str r3, [r1]
ldr r1, =0xfd9573f5
str r1, [r0, #0x200]
movs r1, #0x10
str r1, [r0, #8]
ldr r0, =0x7d001
blx r0
str r0, [r4, #4]
ldr r0, =0x{target + 1:x}
blx r0
str r0, [r4, #8]
wait_rewrite:
ldr r0, [r4, #12]
cmp r0, #0
beq wait_rewrite
ldr r0, =0x{target + 1:x}
blx r0
str r0, [r4, #16]
done:
b done
");
                cpu.IsHalted = false;
                RunFor(1_000);
                Equal(42, Read(Results), "Target executes before erasing its bank");
                Equal(19, Read(Results + 4), "Independent bank executes during erase");
                Equal(0, Read(Results + 8), "Busy bank instruction is still pending");
                Equal(0x100, Read(FaultStatus) & 0xff00, "Instruction BusFault status");
                Equal(5, Read(InterruptState) & 0x1ff, "Instruction BusFault is active");
                CheckFlashErrorLine(8, true, "Instruction collision sets EFM access error");
                RunFor(17_000);
                Equal(0x89, Read(Status), "Erase completes with instruction fault still recorded");
                Equal(42, Read(Results + 8), "Busy bank instruction is retried after erase");
            }

            public void CheckDFlashRewrite()
            {
                const uint target = 0x13f800;
                EraseSector(target);
                ProgramWord(target, 0x47702055);
                Write(Results + 0xc, 1);
                RunFor(1_000);
                Equal(85, Read(Results + 0x10), "Rewritten DFlash instructions replace the cached translation");
            }

            public void CheckVectorCollision()
            {
                const uint hardFault = 3, supervisorCall = 11, vectorFault = 1 << 1;
                const ulong hardFaultStatus = 0xe000ed2c;
                var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                var image = CreateErasedPFlash();
                // Both vectors point to runnable SRAM code if the busy bank accidentally answers.
                foreach(var vector in new[] { hardFault, supervisorCall })
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)(PFlashUpper + 4 * vector)), BusFaultHandler | 1);
                }
                cpu.IsHalted = true;
                LoadSyntheticPFlash(image);
                cpu.SP = 0x20003000;
                cpu.PC = Code | 1;
                cpu.VectorTableOffset = PFlashUpper;
                cpu.AssembleBlock(Code, @"
movs r4, #0
svc #0
b .");
                cpu.AssembleBlock(BusFaultHandler, @"
movs r4, #1
b .");
                Write(Control, Read(Control) | AccessError);
                Write(PFlashUpper + 0x400, 0);
                Write(PFlashUpper + 0x404, 0);
                Launch(0x02);
                cpu.IsHalted = false;
                RunFor(10);
                cpu.IsHalted = true;
                CheckFlashErrorLine(AccessError, true, "The vector read hits a busy bank");
                Equal(vectorFault, Read(hardFaultStatus) & vectorFault, "Vector fetch sets HFSR.VECTTBL");
                Equal(0, Read(FaultStatus) & 0xff00, "No data BusFault is reported for vector fetch");
                Equal(1, nvic.Lockup.IsSet ? 1u : 0u, "The replacement HardFault vector is also inaccessible");
                Equal(0, (uint)cpu.GetRegister(4).RawValue, "Neither handler executes");
            }

            public void CheckDataCollision(uint eraseSector, uint target)
            {
                const uint untouched = 0xa5a5a5a5;
                LoadSyntheticPFlash();
                ProgramWord(target, 0x5a);
                var first = Read(0);
                PrepareFaultHandler();
                cpu.AssembleBlock(Code, $@"
ldr r3, =0x{target:x}
ldrb r1, [r3]
ldr r2, =0x20000500
str r1, [r2, #4]
ldr r0, =0x{eraseSector:x}
movs r1, #0
str r1, [r0]
ldr r0, =0x40010000
ldr r1, =0xfd9573f5
str r1, [r0, #0x200]
movs r1, #0x10
str r1, [r0, #8]
ldrb r1, [r3]
str r1, [r2]
done:
nop // Keep the core runnable for the later DMA start. Stock TLib treats a self-branch as WFI.
b done
");
                cpu.IsHalted = false;
                RunFor(1_000);
                Equal(0x5a, Read(Results + 4), "CPU warmed the target before erase");
                Equal(0x8200, Read(FaultStatus) & 0xff00, "Precise data BusFault with valid address");
                Equal(target, Read(FaultAddress), "BusFault address points to the busy flash location");
                Equal(5, Read(InterruptState) & 0x1ff, "Data BusFault is active");
                CheckFlashErrorLine(AccessError, true, "Data collision sets EFM access error");
                Write(Status, AccessError);

                Write(DMAClockGate, 1);
                Write(DMADescriptor + 4, 0x02020004);
                Write(DMADescriptor + 8, 4);
                Write(DMAErrorEnable, 1);
                PrepareDMARead();
                CheckBusyDMARead();
                Write(DMADescriptor, 0);
                Write(DMAStart, 1);
                Equal(1, Read(DMADone), "Independent bank completes the transfer while erase runs");
                Equal(0, dma.ErrorIRQ.IsSet ? 1u : 0u, "DMA source error IRQ clears after W1C");
                Equal(first, Read(DMAResult), "DMA read from the independent bank");

                RunFor(17_000);
                Equal(0x89, Read(Status), "Erase completes with data fault still recorded");
                Equal(0xff, Read(Results), "Retry reads the erased byte after BusFault returns");
                Write(Status, 8);
                CheckFlashErrorLine(0x81, false, "Acknowledging EFM access error lowers its IRQ");

                cpu.IsHalted = true;
                const uint data = 0x13579bdf;
                Write(Status, Done);
                Write(target, data);
                Write(target + 4, ~data);
                PrepareDMARead();
                Write(DMAStart, 1);
                Equal(1, Read(DMADone), "Staging a phrase leaves its bank readable until CMD");
                Equal(uint.MaxValue, Read(DMAResult), "DMA still sees erased flash before CMD");
                CheckFlashErrorLine(Idle, false, "Staging alone leaves EFM idle");

                PrepareDMARead();
                Launch(0x02);
                var emulation = EmulationManager.Instance.CurrentEmulation;
                emulation.RunFor(TimeInterval.FromNanoseconds(44_999));
                CheckBusyDMARead();
                Write(Status, AccessError);
                CheckFlashErrorLine(0, false, "The program remains busy after clearing the DMA collision");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                CheckFlashErrorLine(Idle | Done, false, "Programming finishes at 45 us despite the DMA collision");
                // Retry the faulting descriptor without rewriting its addresses or count.
                Write(DMAStart, 1);
                Equal(1, Read(DMADone), "DMA can read the programmed bank at the deadline");
                Equal(0, Read(DMAError), "The retry leaves the DMA channel error clear");
                Equal(data, Read(DMAResult), "DMA sees the committed word at the deadline");
                Equal(~data, Read(target + 4), "The entire phrase survives the collision");

                // The CPU starts a second DMA read of the same source while its bank programs the next phrase.
                PrepareDMARead();
                Write(Status, Done);
                Write(target + FlashPhraseBytes, ~data);
                Write(target + FlashPhraseBytes + 4, data);
                Launch(0x02);
                CheckGuestDMAStart();
                CheckDMAReadError();
                Write(Status, AccessError);
                RunFor(45);
                CheckFlashErrorLine(Idle | Done, false, "Guest-triggered DMA does not cancel programming");
                Equal(~data, Read(target + FlashPhraseBytes), "The next phrase commits after the DMA error");

                void PrepareDMARead()
                {
                    Write(DMADone, 1);
                    Write(DMAResult, untouched);
                    Write(DMADescriptor, target);
                    Write(DMADescriptor + 0x10, DMAResult);
                    Write(DMADescriptor + 0x14, 0x00010004);
                }

                void CheckBusyDMARead()
                {
                    CheckFlashErrorLine(0, false, "EFM is busy with no prior access error");
                    Write(DMAStart, 1);
                    CheckDMAReadError();
                }

                void CheckDMAReadError()
                {
                    CheckFlashErrorLine(AccessError, true, "DMA alone asserts the EFM access error");
                    Equal(1, Read(DMAError), "DMA collision sets the channel error flag");
                    Equal(0x80000200, Read(DMAErrorStatus), "Busy flash marks a DMA source bus error");
                    Equal(1, dma.ErrorIRQ.IsSet ? 1u : 0u, "DMA source error IRQ is asserted");
                    Equal(0, Read(DMADone), "DMA collision does not complete the channel");
                    Equal(untouched, Read(DMAResult), "DMA collision leaves the destination untouched");
                    Write(DMAError, 1);
                    Write(DMAErrorStatus, uint.MaxValue);
                    Equal(0, dma.ErrorIRQ.IsSet ? 1u : 0u, "DMA source error IRQ clears after W1C");
                    CheckFlashErrorLine(AccessError, true, "Clearing the DMA error preserves the EFM error");
                }
            }

            private void CheckGuestDMAStart()
            {
                CheckFlashErrorLine(0, false, "The bank is busy before the guest starts DMA");
                Write(FaultStatus, 0x8200); // Clear the earlier LDRB fault.
                cpu.AssembleBlock(InstructionData, $@"
movw r0, #{DMAStart & 0xffff}
movt r0, #{DMAStart >> 16}
movs r1, #1
movs r2, #0
str.n r1, [r0]
adds r2, #1
b .");
                cpu.PC = InstructionData | 1;
                uint starts = 0, collisions = 0;
                uint ObserveStart(uint value, long offset)
                {
                    if(offset == 0x20 && value == 1 && bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, cpu))
                    {
                        starts++;
                    }
                    return value;
                }
                void ObserveCollision(bool high)
                {
                    if(high && bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, dma))
                    {
                        collisions++;
                    }
                }

                bus.SetHookBeforePeripheralWrite<uint>(dma, ObserveStart);
                efm.ErrorIRQ.AddStateChangedHook(ObserveCollision);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(10);
                }
                finally
                {
                    cpu.IsHalted = true;
                    efm.ErrorIRQ.RemoveStateChangedHook(ObserveCollision);
                    bus.SetHookBeforePeripheralWrite<uint>(dma, null);
                }
                Equal(1, starts, "The CPU writes DMA START exactly once");
                Equal(1, collisions, "The DMA is the initiator when EFM asserts ACCERR");
                Equal(0, Read(FaultStatus) & 0xff00, "The DMA read does not raise a CPU BusFault");
                Equal(1, (uint)cpu.GetRegister(2).RawValue, "The instruction following START executes exactly once");
            }

            public void CheckLaunchCollision(uint routine, uint eraseSector)
            {
                LoadSyntheticPFlash();
                // STR launching the command precedes MOVS, STR and BX LR in the flash routine.
                ProgramWord(routine, 0x23666081, 0x47706013);
                PrepareFaultHandler();
                cpu.AssembleBlock(Code, $@"
ldr r0, =0x{eraseSector:x}
movs r1, #0
str r1, [r0]
ldr r0, =0x40010000
ldr r1, =0xfd9573f5
str r1, [r0, #0x200]
movs r1, #0x10
ldr r2, =0x20000500
ldr r3, =0x{routine + 1:x}
blx r3
done:
b done
");
                cpu.IsHalted = false;
                RunFor(1_000);
                Equal(0x100, Read(FaultStatus) & 0xff00, "Erase command faults the following instruction fetch");
                Equal(0, Read(Results), "Following flash store remains pending while erase is busy");
                Equal(8, Read(Status), "Launch store completed and started the erase");
                RunFor(17_000);
                Equal(0x66, Read(Results), "Faulting fetch resumes and executes the pending store");
                Equal(0x89, Read(Status), "Erase and flash fault completion status");
            }

            public void CheckGuestSwapProfile(bool startsInBankB, string directory)
            {
                var profile = Path.Combine(directory, "guest-swap");
                if(!startsInBankB)
                {
                    YuntuFlashProfile.Create(directory, profile, startsInBankB);
                }
                YuntuFlashProfile.Load(machine, profile, startsInBankB);
                CheckBankSwap(startsInBankB);

                var pflash = File.ReadAllBytes(Path.Combine(directory, "pflash.bin"));
                var dflash = File.ReadAllBytes(Path.Combine(directory, "dflash.bin"));
                BinaryPrimitives.WriteUInt32LittleEndian(pflash.AsSpan(BankBytes + (int)BankProbeOffset), BankBProbeWord);
                BinaryPrimitives.WriteUInt32LittleEndian(dflash.AsSpan((int)(PersistentDFlash - DFlashStart)), PersistentDFlashWord);
                if(startsInBankB)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(pflash.AsSpan((int)BankProbeOffset), BankAProbeWord);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dflash.AsSpan((int)(BankBDFlash - DFlashStart)), BankBDFlashWord);
                }
                YuntuFlashProfile.CheckFiles(machine, directory, profile, pflash, !startsInBankB, dflash);
            }

            public void CheckBootEraseProfile(string directory)
            {
                var profile = Path.Combine(directory, "boot-erase");
                YuntuFlashProfile.Create(directory, profile, startsInBankB: true);
                YuntuFlashProfile.Load(machine, profile, expectedBankB: true);
                CheckBootNVRErase();
                var original = File.ReadAllBytes(Path.Combine(directory, "pflash.bin"));
                YuntuFlashProfile.CheckFiles(machine, directory, profile, original, bankB: false, allowJournal: false);
            }

            public void CheckBankSwap(bool startsInBankB)
            {
                const int dflashSectorBytes = 0x400;
                var activeWord = startsInBankB ? BankBProbeWord : uint.MaxValue;
                var programmedWord = startsInBankB ? BankAProbeWord : BankBProbeWord;
                var bootInfo = startsInBankB ? BootInfo : 0;
                var activeReset = Read(ResetVector);
                var alternateReset = Read(PFlashUpper + ResetVector);
                if(activeReset == alternateReset)
                {
                    throw new RecoverableException("The bank reset vectors must distinguish the two mappings");
                }
                Equal(Idle | bootInfo, Read(Status), "Initial boot bank and idle status");
                Equal(activeWord, Read(BankProbeOffset), "Active bank word before swapping");
                cpu.IsHalted = false;
                CheckScheduler(Scheduler(startsInBankB), "Initial bank");

                cpu.IsHalted = true;
                if(!startsInBankB)
                {
                    ProgramWord(PersistentDFlash, PersistentDFlashWord);
                }
                else
                {
                    Equal(BankBDFlashWord, Read(BankBDFlash), "Reopening bank B retains its DFlash write in place");
                }
                Equal(PersistentDFlashWord, Read(PersistentDFlash), "Shared DFlash word before swapping");
                ProgramWord(PFlashUpper + BankProbeOffset, programmedWord);
                Write(Status, Fail | AccessError | Done);
                Launch(BootSwap);
                RunFor(startsInBankB ? 15_000u : 30u);
                Equal(bootInfo, Read(Status), "Boot swap is busy and retains the original mapping");
                if(startsInBankB)
                {
                    Equal(alternateReset, Read(PFlashUpper + ResetVector), "Inactive reset vector remains visible during swap");
                }
                else
                {
                    Equal(activeReset, Read(ResetVector), "Active reset vector remains visible during swap");
                }
                RunFor(startsInBankB ? 2_000u : 30u);
                Equal(Idle | Done | bootInfo, Read(Status), "Boot swap completes with the old mapping until reset");
                Equal(activeReset, Read(ResetVector), "Active reset vector before reset");
                Equal(programmedWord, Read(PFlashUpper + BankProbeOffset), "Programmed word remains in the inactive bank");

                RequestGuestReset();
                Equal(Idle | (bootInfo ^ BootInfo), Read(Status), "Reset activates the alternate bank");
                Equal(alternateReset, Read(ResetVector), "Alternate reset vector is now active");
                Equal(activeReset, Read(PFlashUpper + ResetVector), "Previously active reset vector is now inactive");
                Equal(programmedWord, Read(BankProbeOffset), "Newly active bank retains the programmed word");
                Equal(activeWord, Read(PFlashUpper + BankProbeOffset), "Previously active bank retains its prior word");
                Equal(PersistentDFlashWord, Read(PersistentDFlash), "Shared DFlash word survives the swap and reset");
                if(startsInBankB)
                {
                    Equal(BankBDFlashWord, Read(BankBDFlash), "Bank A sees the DFlash word programmed under bank B");
                    if(bus.ReadBytes(BankBDFlash + sizeof(uint), dflashSectorBytes - sizeof(uint)).Any(value => value != byte.MaxValue))
                    {
                        throw new RecoverableException("The bank B DFlash probe must occupy a sector by itself");
                    }
                    EraseSector(BankBDFlash);
                    CheckStatusAndWord(Idle | Done, BankBDFlash, uint.MaxValue, "Restore the probe sector under bank A");
                }
                else
                {
                    ProgramWord(BankBDFlash, BankBDFlashWord);
                    Equal(BootInfo | Idle | Done, Read(Status), "DFlash program completes while bank B is active");
                }
                Write(Status, Done);
                cpu.IsHalted = false;
                CheckScheduler(Scheduler(!startsInBankB), "Remapped bank");
            }

            public void CheckBootNVRErase()
            {
                const uint eraseNVR = 0x41, bootNVRAddress = 0x10020000, bootNVRKey = 0x65fe9a;
                const ulong nvrAddress = Control + 0x18, bootNVRUnlock = Control + 0x304;
                var bankBVector = Read(ResetVector);
                var bankAVector = Read(PFlashUpper + ResetVector);
                Equal(Idle | BootInfo, Read(Status), "Boot NVR initially selects bank B");

                Write(Control, Read(Control) | AccessError | Done);
                Write(nvrAddress, bootNVRAddress);
                Launch(eraseNVR);
                CheckFlashErrorLine(Idle | BootInfo | AccessError, true, "Boot NVR erase requires its own unlock");
                Write(Status, AccessError);

                Write(bootNVRUnlock, bootNVRKey);
                Write(nvrAddress, 0x10010000);
                Launch(eraseNVR);
                CheckFlashErrorLine(Idle | BootInfo | AccessError, true, "Boot NVR unlock does not authorize OTP erase");
                Write(Status, AccessError);

                Write(nvrAddress, bootNVRAddress);
                Launch(eraseNVR);
                Equal(BootInfo, Read(Status), "Unlocked Boot NVR erase starts in bank B");
                Equal(bankAVector, Read(PFlashUpper + ResetVector), "Bank A remains readable during erase");
                try
                {
                    Read(ResetVector);
                    throw new RecoverableException("Boot NVR erase left bank B readable");
                }
                catch(BusAccessException)
                {
                    CheckFlashErrorLine(BootInfo | AccessError, true, "Boot NVR erase makes bank B busy");
                }
                RequestGuestReset();
                Equal(Idle | BootInfo, Read(Status), "Reset during erase preserves bank B");
                Equal(bankBVector, Read(ResetVector), "Interrupted erase preserves the active vector");

                Write(nvrAddress, bootNVRAddress);
                Launch(eraseNVR);
                Equal(Idle | BootInfo | AccessError, Read(Status), "Reset clears the Boot NVR unlock");
                Write(Status, AccessError);

                Write(Control, Read(Control) | Done);
                Write(bootNVRUnlock, bootNVRKey);
                Launch(eraseNVR);
                RunFor(15_999);
                Equal(BootInfo, Read(Status), "Boot NVR remains busy one microsecond before the erase deadline");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, "Completion IRQ stays low during erase");
                RunFor(1);
                Write(bootNVRUnlock, 0);
                Equal(Idle | Done | BootInfo, Read(Status), "Erase completes before changing the live mapping");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, "Erase asserts the completion IRQ");
                Equal(bankBVector, Read(ResetVector), "Bank B remains mapped until the reset");

                RequestGuestReset();
                Equal(Idle, Read(Status), "Reset applies the erased Boot NVR selection");
                Equal(bankAVector, Read(ResetVector), "Bank A vector is now active");
                cpu.IsHalted = false;
                CheckScheduler(Scheduler(bankB: false), "Bank A after Boot NVR erase");
            }

            public void CheckRecovery(bool startsInBankB, string directory, RecoveryStep step)
            {
                var profile = Path.Combine(directory, startsInBankB ? "B" : "A");
                if(step == RecoveryStep.InterruptProgram)
                {
                    YuntuFlashProfile.Create(directory, profile, startsInBankB);
                }
                var bankB = step == RecoveryStep.ReopenSwap ? !startsInBankB : startsInBankB;
                YuntuFlashProfile.Load(machine, profile, bankB);
                var expected = File.ReadAllBytes(Path.Combine(directory, "pflash.bin"));
                var vectorA = BinaryPrimitives.ReadUInt32LittleEndian(expected.AsSpan((int)ResetVector));
                var vectorB = BinaryPrimitives.ReadUInt32LittleEndian(expected.AsSpan(BankBytes + (int)ResetVector));
                Equal(bankB ? vectorB : vectorA, Read(ResetVector), "Active reset vector matches the backup");
                Equal(bankB ? vectorA : vectorB, Read(PFlashUpper + ResetVector), "Inactive reset vector matches the backup");

                switch(step)
                {
                    case RecoveryStep.InterruptProgram:
                        InterruptPFlashProgram(startsInBankB);
                        break;
                    case RecoveryStep.InterruptSwap:
                        RetryPFlashAndInterruptSwap(startsInBankB);
                        break;
                    case RecoveryStep.RetrySwap:
                        RetryBootSwap(startsInBankB);
                        bankB = !startsInBankB;
                        break;
                    case RecoveryStep.ReopenSwap:
                        CheckUpdateBank(bankB, updatedBankActive: true);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(step));
                }

                // The on-disk bank order stays fixed even after the guest remaps PFlash.
                var target = (startsInBankB ? 0 : BankBytes) + (int)BankProbeOffset;
                BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(target), RecoveryCheckpoint);
                if(step != RecoveryStep.InterruptProgram)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(target + (int)FlashPhraseBytes), RecoveryRetryWord);
                }
                YuntuFlashProfile.CheckFiles(machine, directory, profile, expected, bankB, allowJournal: step != RecoveryStep.InterruptProgram);
            }

            public void InterruptPFlashProgram(bool startsInBankB)
            {
                const uint target = PFlashUpper + BankProbeOffset;
                var bootInfo = startsInBankB ? BootInfo : 0;
                Equal(Idle | bootInfo, Read(Status), "The profile starts from the requested bank");
                CheckRecoveryPhrases(target, uint.MaxValue, uint.MaxValue);
                ProgramWord(target, RecoveryCheckpoint);
                Write(Status, Done);
                Write(target + FlashPhraseBytes, RecoveryRetryWord);
                Write(target + FlashPhraseBytes + 4, uint.MaxValue);
                Launch(0x03);
                RunFor(20);
                Equal(bootInfo, Read(Status), "The second phrase has not committed");
            }

            public void RetryPFlashAndInterruptSwap(bool startsInBankB)
            {
                CheckUpdateBank(startsInBankB, updatedBankActive: false, retryWord: uint.MaxValue);
                ProgramWord(PFlashUpper + BankProbeOffset + FlashPhraseBytes, RecoveryRetryWord);
                Write(Status, Done);
                Launch(BootSwap);
                RunFor(startsInBankB ? 15_000u : 30u);
                Equal(startsInBankB ? BootInfo : 0, Read(Status), "The boot swap has not committed after reprogramming the phrase");
            }

            public void RetryBootSwap(bool startsInBankB)
            {
                CheckUpdateBank(startsInBankB, updatedBankActive: false);
                var alternateVector = Read(PFlashUpper + ResetVector);
                Write(Status, Fail | AccessError | Done);
                Launch(BootSwap);
                RunFor(startsInBankB ? 16_000u : 45u);
                Equal(Idle | Done | (startsInBankB ? BootInfo : 0), Read(Status), "The retry commits the swap before remapping");
                RequestGuestReset();
                Equal(alternateVector, Read(ResetVector), "Guest reset selects the original alternate bank vector");
                CheckUpdateBank(!startsInBankB, updatedBankActive: true);
            }

            public void CheckUpdateBank(bool bankB, bool updatedBankActive, uint retryWord = RecoveryRetryWord)
            {
                var target = (updatedBankActive ? 0u : PFlashUpper) + BankProbeOffset;
                var label = bankB ? "Bank B" : "Bank A";
                Equal(Idle | (bankB ? BootInfo : 0), Read(Status), $"{label} starts with the expected flash mapping");
                CheckRecoveryPhrases(target, RecoveryCheckpoint, retryWord);
                cpu.IsHalted = false;
                CheckScheduler(Scheduler(bankB), label);
                cpu.IsHalted = true;
            }

            private void CheckRecoveryPhrases(uint target, uint first, uint second)
            {
                Equal(first, Read(target), "First recovery phrase");
                Equal(uint.MaxValue, Read(target + 4), "First recovery phrase tail remains erased");
                Equal(second, Read(target + FlashPhraseBytes), "Second recovery phrase");
                Equal(uint.MaxValue, Read(target + FlashPhraseBytes + 4), "Second recovery phrase tail remains erased");
            }

            private void RequestGuestReset()
            {
                Write(RcuResetStatus, Read(RcuResetStatus));
                cpu.AssembleBlock(Code, @"
cpsid i
dsb sy
ldr r0, =0xe000ed0c
ldr r1, =0x05fa0004
str r1, [r0]
dsb sy
b .
");
                RunGuestReset(Code);
            }

            private void RunGuestReset(uint entry)
            {
                cpu.PC = entry | 1;
                var reset = false;
                void HaltOnReset(IMachine _)
                {
                    cpu.IsHalted = true;
                    reset = true;
                }
                machine.MachineReset += HaltOnReset;
                try
                {
                    cpu.IsHalted = false;
                    RunFor(1_000);
                    if(!reset)
                    {
                        throw new RecoverableException($"Guest execution did not reset the MCU. PC={cpu.PC}");
                    }
                    Equal(1u << 8, Read(RcuResetStatus), "Guest SYSRESETREQ sets RSSR.SW");
                }
                finally
                {
                    machine.MachineReset -= HaltOnReset;
                }
            }

            private void CheckScheduler(uint address, string bank)
            {
                var reached = false;
                cpu.AddHook(address, (_, _) => reached = true);
                RunFor(100_000);
                if(!reached)
                {
                    throw new RecoverableException($"{bank} did not reach the FreeRTOS scheduler");
                }
            }

            private void PrepareCPU()
            {
                Write(Vectors, 0x20003000);
                Write(Vectors + 4, Code | 1);
                cpu.VectorTableOffset = Vectors;
            }

            private void PrepareFaultHandler()
            {
                PrepareCPU();
                Write(Control, 0x00180308);
                Write(FaultControl, 1u << 17);
                Write(Vectors + 0x14, BusFaultHandler | 1);
                cpu.AssembleBlock(BusFaultHandler, @"
ldr r0, =0x40010004
wait_flash:
ldr r1, [r0]
tst r1, #0x80
beq wait_flash
bx lr
");
            }

            private void Launch(uint command)
            {
                Write(CommandUnlock, 0xfd9573f5);
                Write(Command, command);
            }

            private void StartTimedErase()
            {
                Write(DFlashStart, 0);
                Launch(0x10);
            }

            private void CheckDFlashProgramDeadline(uint address, uint command, ulong microseconds)
            {
                const uint word = 0x19473562;
                Write(address, word);
                Write(address + 4, uint.MaxValue);
                Launch(command);
                var description = $"DFlash command 0x{command:x2} with TIMING1=0x{Read(ProgramTiming):x8}";
                CheckCommandDeadline(microseconds, description);
                Equal(word, Read(address), $"{description}: programmed word");
            }

            private void CheckCommandDeadline(ulong remainingMicroseconds, string description)
            {
                RunFor(remainingMicroseconds - 1);
                Equal(0, Read(Status), $"{description}: final microsecond still busy");
                Equal(0, efm.IRQ.IsSet ? 1u : 0u, $"{description}: completion IRQ still low");
                RunFor(1);
                Equal(Idle | Done, Read(Status), $"{description}: completion status");
                Equal(1, efm.IRQ.IsSet ? 1u : 0u, $"{description}: completion IRQ high");
                Write(Status, Done);
            }

            private void EraseSector(uint address)
            {
                Write(Status, 0x49);
                Write(address, 0);
                Launch(0x10);
                RunFor(17_000);
            }

            private void ProgramWord(uint address, uint word, uint tail = uint.MaxValue)
            {
                Write(Status, 0x49);
                Write(address, word);
                Write(address + 4, tail);
                Launch(0x03);
                RunFor(100);
                Equal(word, Read(address), "Programmed first flash word");
                Equal(tail, Read(address + 4), "Programmed second flash word");
                Equal(0x81, Read(Status) & 0xff, "Program command status");
            }

            private void CheckProgramResult(uint status, uint value, string description)
            {
                Equal(status, Read(Results + 8), $"{description} status");
                Equal(value, Read(Results + 0xc), $"{description} return value");
            }

            private void CheckStatusAndWord(uint status, uint address, uint word, string description)
            {
                Equal(status, Read(Status), $"{description} status");
                Equal(word, Read(address), $"{description} flash word");
            }

            private void CheckPoweredDownFlash(string mode, params uint[] addresses)
            {
                foreach(var address in addresses)
                {
                    try
                    {
                        Read(address);
                        throw new RecoverableException($"{mode} left flash at 0x{address:x} readable");
                    }
                    catch(BusAccessException)
                    {
                    }
                }
            }

            private void CheckFlashErrorLine(uint status, bool asserted, string description)
            {
                Equal(status, Read(Status), $"{description} status");
                Equal(asserted ? 1u : 0u, efm.ErrorIRQ.IsSet ? 1u : 0u, $"{description} IRQ");
            }

            private static void Equal(uint expected, uint actual, string description)
            {
                if(expected != actual)
                {
                    throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
                }
            }

            private uint Read(ulong address) => bus.ReadDoubleWord(address);
            private void Write(ulong address, uint value) => bus.WriteDoubleWord(address, value);
            private static void RunFor(ulong microseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

            private const uint PFlashUpper = 0x80000, DFlashStart = 0x100000, ResetVector = 4;
            private const uint FlashPhraseBytes = 8;
            private const uint BankProbeOffset = 0x7d000;
            private const uint BankAProbeWord = 0x01234567, BankBProbeWord = 0x89abcdef;
            private const uint BankBDFlash = 0x13f400, BankBDFlashWord = 0x792451ae;
            private const uint RecoveryCheckpoint = 0x71a603d5, RecoveryRetryWord = 0x26cb4e89;
            private const uint PersistentDFlash = 0x13ff00, PersistentDFlashWord = 0x13250311;
            private const int BankBytes = 0x80000;
            private const uint BootSwap = 0x30, Done = 1, AccessError = 1 << 3, Fail = 1 << 6, Idle = 1 << 7;
            private const uint CorrectableError = 1 << 1, UncorrectableError = 1 << 2;
            private const uint DoneInterrupt = 1 << 18, AccessErrorInterrupt = 1 << 19, ECCInterrupt = 1 << 21;
            private const uint BootInfo = 1 << 15;
            private const uint Vectors = 0x20000000, Code = 0x20000100, BusFaultHandler = 0x20000200;
            private const uint InstructionData = 0x20000400, Results = 0x20000500, DMAResult = 0x20000600;
            private const uint ECCHandler = 0x20000300;
            private const ulong Control = 0x40010000, Status = Control + 4, Command = Control + 8;
            private const ulong MirrorOffset = 0x800;
            private const ulong ProgramTiming = Control + 0x10, EraseTiming = Control + 0x14;
            private const ulong CoreClockDividers = 0x4007c004;
            private const ulong RcuResetStatus = 0x4007f000;
            private const ulong Protection = Control + 0x28, CommandUnlock = Control + 0x200;
            private const ulong DFlashProtection = Control + 0x2c;
            private const ulong ErrorAddress = Control + 0x30;
            private const ulong NVICEnable = 0xe000e100, NVICPending = 0xe000e200, NVICClearPending = 0xe000e280;
            private const ulong InterruptState = 0xe000ed04, FaultControl = 0xe000ed24;
            private const ulong FaultStatus = 0xe000ed28, FaultAddress = 0xe000ed38;
            private const ulong DMAError = 0x4000800c, DMAErrorEnable = 0x40008010, DMAErrorStatus = 0x40008014;
            private const ulong DMAClockGate = 0x4007d020;
            private const ulong DMAStart = 0x40008020, DMADone = 0x40008024, DMADescriptor = 0x40008400;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly YuntuEFM efm;
            private readonly YuntuDMA dma;
        }
    }
}
