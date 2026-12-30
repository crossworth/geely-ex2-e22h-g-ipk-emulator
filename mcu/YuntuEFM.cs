using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Memory
{
    public sealed class YuntuEFM : IDoubleWordPeripheral, IKnownSize, IDisposable
    {
        public YuntuEFM(IMachine machine, YuntuHCU hcu, YuntuCortexM cpu, YuntuSystemClock systemClock,
            YuntuPowerController power, YuntuResetController resetController)
        {
            this.machine = machine;
            this.hcu = hcu;
            this.cpu = cpu;
            this.systemClock = systemClock;
            this.power = power;
            this.resetController = resetController;
            cpu.AddHookAtInterruptBegin(ObserveInstructionFault);
            machine.MachineReset += OnMachineReset;
            ProgramFlash = new MappedMemory(null, ProgramFlashSize) { ResetByte = byte.MaxValue };
            timer = new YuntuCycleTimer(machine.ClockSource, this, "flash command", limit: 1, workMode: WorkMode.OneShot);
            timer.LimitReached += Complete;
            systemClock.ClockChanged += OnClockChanged;
            power.RegisterLowPowerParticipant(CanAcknowledgeLowPower);
            Array.Fill(data, byte.MaxValue);
            Reset();
        }

        public long Size => 0x308;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO ErrorIRQ { get; } = new GPIO();
        public GPIO ECCIRQ { get; } = new GPIO();
        public event Action<byte> CommandStarted;
        // Report the guest address even when the physical PFlash banks are swapped.
        public int? ActiveProgramAddress => (status & Idle) == 0 && IsProgramCommand(command) ? pendingOffset : null;
        public int? ActiveEraseAddress => (status & Idle) == 0 && (IsSectorErase(command) || IsBlockErase(command)) ? pendingOffset : null;

        public void SynchronizeTimedAccesses()
        {
            // A timed word in the middle of LDM/STM would replay the earlier words on stock TLib.
            YuntuCortexM.InstallTimedAccessHooks(machine, this, offset => offset <= NVRData1 ? Access.ReadAndWrite : 0);
            EnsureProgramTraps();
        }

        private void PrepareAccess(long offset)
        {
            if(offset <= NVRData1)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
        }

        public void ReportCorrectableECCError()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                status |= CorrectableError;
                UpdateInterrupts();
            });
        }

        public void ReportUncorrectableECCError(uint address)
        {
            if(address >= ProgramFlashSize + DataFlashSize)
            {
                throw new ArgumentOutOfRangeException(nameof(address), "The ECC address must be in PFlash or DFlash");
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                // ERR_ADDR is documented for the main array. DFlash still signals UNRECOVERR.
                if(address < ProgramFlashSize)
                {
                    errorAddress = address;
                }
                status |= UncorrectableError;
                UpdateInterrupts();
            });
        }

        public void LoadProgramFlash(string path, bool remapped = false, bool persistent = false)
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            EnsureProgramFlashCanBeReplaced();
            ReplaceProgramFlash(path, remapped, persistent);
        }

        public void LoadProgramFlashProfile(string path, string bootBankPath, string bank = "auto")
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            ReplaceProgramFlashProfile(path, bootBankPath, bank);
        }

        public void LoadFlashProfile(string programPath, string dataPath, string bootBankPath, string bank = "auto")
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            // Keep the current DFlash open until the new marker and PFlash have both been accepted.
            FileStream nextData = null;
            try
            {
                var contents = ReadDataFlashImage(dataPath, persistent: true, ref nextData);
                ReplaceProgramFlashProfile(programPath, bootBankPath, bank);
                dataBacking?.Dispose();
                dataBacking = nextData;
                nextData = null;
                ApplyDataFlash(contents);
            }
            finally
            {
                nextData?.Dispose();
            }
        }

        private void ReplaceProgramFlashProfile(string path, string bootBankPath, string bank)
        {
            EnsureProgramFlashCanBeReplaced();
            var marker = OpenBootBank(bootBankPath, out var savedRemap);
            try
            {
                // An explicit bank only changes the live mapping. BOOT_SWAP owns the saved selection.
                var remapped = bank switch
                {
                    "auto" => savedRemap,
                    "A" => false,
                    "B" => true,
                    _ => throw new ArgumentException("Expected auto, A or B", nameof(bank)),
                };
                ReplaceProgramFlash(path, remapped, persistent: true);
                bootBacking?.Dispose();
                bootBacking = marker;
                // A committed swap belongs to the previous profile's Boot NVR.
                pendingBootRemap = null;
            }
            catch
            {
                marker.Dispose();
                throw;
            }
        }

        private void EnsureProgramFlashCanBeReplaced()
        {
            if((status & Idle) == 0 || (words != 0 && address < ProgramFlashSize))
            {
                throw new InvalidOperationException("Cannot replace the PFlash image while PFlash data is staged or a flash command is running");
            }
        }

        private void ReplaceProgramFlash(string path, bool remapped, bool persistent)
        {
            var contents = LoadFlashImage(path, persistent, ref programBacking,
                size => size == ProgramFlashSize, "Invalid YTM32B1ME0 PFlash image size");
            programRemapped = remapped;
            if(remapped)
            {
                ProgramFlash.WriteBytes(0, contents, ProgramBlockSize, ProgramBlockSize);
                ProgramFlash.WriteBytes(ProgramBlockSize, contents, 0, ProgramBlockSize);
            }
            else
            {
                ProgramFlash.WriteBytes(0, contents);
            }
            EnsureProgramTraps();
            InvalidateCode(0, ProgramFlashSize);
        }

        public void LoadDataFlash(string path, bool persistent)
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            ApplyDataFlash(ReadDataFlashImage(path, persistent, ref dataBacking));
        }

        private byte[] ReadDataFlashImage(string path, bool persistent, ref FileStream backing)
        {
            if((status & Idle) == 0 || (words != 0 && address + words * sizeof(uint) > ProgramFlashSize))
            {
                throw new InvalidOperationException("Cannot replace the DFlash image while DFlash data is staged or a flash command is running");
            }
            return LoadFlashImage(path, persistent, ref backing,
                size => size == DataFlashSize, "Invalid YTM32B1ME0 DFlash image size");
        }

        private void ApplyDataFlash(byte[] contents)
        {
            contents.CopyTo(data, 0);
            InvalidateCode(ProgramFlashSize, DataFlashSize);
        }

        public void LoadHcuNvr(string path)
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            if((status & Idle) == 0 && command == LoadAESKey)
            {
                throw new InvalidOperationException("Cannot replace the HCU NVR image while loading an AES key");
            }
            var contents = File.ReadAllBytes(path);
            if(contents.Length != AESKeyBytes * AESKeySlots)
            {
                throw new ArgumentException("Invalid YTM32B1ME0 HCU NVR image size", nameof(path));
            }
            hcuNVR = contents;
        }

        public void LoadNvrReadImage(string path, uint baseAddress)
            => LoadNVRImage(path, baseAddress, persistent: false);

        public void LoadNvrState(string path, uint baseAddress)
            => LoadNVRImage(path, baseAddress, persistent: true);

        private void LoadNVRImage(string path, uint baseAddress, bool persistent)
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            if((status & Idle) == 0)
            {
                throw new InvalidOperationException("Cannot replace the NVR image while a flash command is running");
            }
            nvrImage = LoadFlashImage(path, persistent, ref nvrBacking,
                size => baseAddress >= NVRStart && baseAddress % NVRPhraseBytes == 0 &&
                    size > 0 && size % NVRPhraseBytes == 0 && size <= (long)NVREndExclusive - baseAddress,
                "The NVR image must cover aligned 8-byte phrases in the NVR address range");
            nvrBase = baseAddress;
            ApplyCustomerProtection();
        }

        private void ApplyCustomerProtection()
        {
            if(nvrImage == null)
            {
                return;
            }
            // The ME0 NVR demo supplies one mask/tag phrase per physical PFlash block.
            for(var block = 0; block < DataBank; block++)
            {
                var offset = (long)CustomerProtectionStart + block * NVRPhraseBytes - nvrBase;
                if(offset < 0 || offset > nvrImage.Length - NVRPhraseBytes)
                {
                    continue;
                }
                var phrase = nvrImage.AsSpan((int)offset, NVRPhraseBytes);
                if(BinaryPrimitives.ReadUInt32LittleEndian(phrase.Slice(sizeof(uint))) == CustomerProtectionTag)
                {
                    addressProtection[block] &= BinaryPrimitives.ReadUInt32LittleEndian(phrase);
                }
            }
        }

        public void LoadBootBankState(string path)
        {
            using var pause = machine.ObtainPausedState(internalPause: true);
            if((status & Idle) == 0 && (command == BootSwap || command == EraseNVR))
            {
                throw new InvalidOperationException("Cannot replace the boot-bank file while a Boot NVR command is running");
            }
            var next = OpenBootBank(path, out var remapped);
            if(pendingBootRemap is bool pending && pending != remapped)
            {
                next.Dispose();
                throw new InvalidOperationException("The boot-bank file conflicts with the bank selected for the next reset");
            }
            bootBacking?.Dispose();
            bootBacking = next;
        }

        private static FileStream OpenBootBank(string path, out bool remapped)
        {
            var next = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
            try
            {
                remapped = ReadBootBank(next) ??
                    throw new ArgumentException("The boot-bank file must contain a single A or B byte", nameof(path));
                return next;
            }
            catch
            {
                next.Dispose();
                throw;
            }
        }

        private static bool? ReadBootBank(FileStream stream)
        {
            if(stream.Length != 1) return null;
            stream.Position = 0;
            return stream.ReadByte() switch
            {
                'A' => false,
                'B' => true,
                _ => null,
            };
        }

        public void Dispose()
        {
            machine.MachineReset -= OnMachineReset;
            systemClock.ClockChanged -= OnClockChanged;
            power.UnregisterLowPowerParticipant(CanAcknowledgeLowPower);
            programBacking?.Dispose();
            dataBacking?.Dispose();
            bootBacking?.Dispose();
            nvrBacking?.Dispose();
            ProgramFlash.Dispose();
        }

        public void Reset()
        {
            status = Idle;
            operationClockPaused = false;
            timer.Reset();
            SetBusyBank(NoBank);
            // A live image reload changes the current mapping, not a committed Boot NVR selection.
            if(pendingBootRemap is bool remap && programRemapped != remap)
            {
                var lower = ProgramFlash.ReadBytes(0, ProgramBlockSize);
                var upper = ProgramFlash.ReadBytes(ProgramBlockSize, ProgramBlockSize);
                ProgramFlash.WriteBytes(0, upper);
                ProgramFlash.WriteBytes(ProgramBlockSize, lower);
                programRemapped = remap;
                InvalidateCode(0, ProgramFlashSize);
            }
            pendingBootRemap = null;
            control = 0x00180300;
            command = 0;
            programTiming = ResetProgramTiming;
            eraseTiming = 0x06407D00;
            nvrAddress = nvrData0 = nvrData1 = 0;
            bootNVRUnlocked = false;
            pendingCustomerErase = false;
            errorAddress = 0;
            Array.Fill(addressProtection, uint.MaxValue);
            ApplyCustomerProtection();
            ClearStaging();
            UpdateFlashPower();
            UpdateInterrupts();
        }

        public uint ReadDoubleWord(long offset)
        {
            PrepareAccess(offset);
            unlocked = false;
            switch(offset)
            {
                case Control: return control;
                case Status: return status | (programRemapped ? BootInfo : 0);
                case Command: return command;
                case ProgramTiming: return programTiming;
                case EraseTiming: return eraseTiming;
                case NVRAddress: return nvrAddress;
                case NVRData0: return nvrData0;
                case NVRData1: return nvrData1;
                case 0x24: case 0x28: case 0x2c: return addressProtection[(offset - 0x24) / 4];
                case ErrorAddress: return errorAddress;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            PrepareAccess(offset);
            // CMD must be the next EFM register access after CMD_UNLOCK.
            if(offset != Command && offset != CommandUnlock)
            {
                unlocked = false;
            }
            switch(offset)
            {
                case Control:
                    value &= ControlWritableMask;
                    var changed = control ^ value;
                    var timingChanged = (changed & PrescalerMask) != 0;
                    var retimePendingCommand = timingChanged && timer.Enabled;
                    control = value;
                    if(timingChanged)
                    {
                        UpdateOperationClock();
                        if(retimePendingCommand && machine.GetSystemBus(this).TryGetCurrentCPU(out var currentCpu)
                            && currentCpu == cpu)
                        {
                            // The new flash deadline can fall inside the current translated block.
                            cpu.RequestTranslationBlockRestart(quiet: true);
                        }
                    }
                    if((changed & DeepPowerDownEnable) != 0)
                    {
                        UpdateFlashPower();
                        power.RecheckLowPower();
                    }
                    break;
                case Status: status &= ~(value & ClearableStatus); break;
                case Command: Launch((byte)value); break;
                case ProgramTiming: programTiming = value; break;
                case EraseTiming: eraseTiming = value; break;
                case NVRAddress: nvrAddress = value; break;
                case NVRData0: nvrData0 = value; break;
                case NVRData1: nvrData1 = value; break;
                case 0x24: case 0x28: case 0x2c:
                    addressProtection[(offset - 0x24) / 4] &= value;
                    break;
                case ErrorAddress: errorAddress = value; break;
                case CommandUnlock: unlocked = value == UnlockKey; break;
                case CustomerKey:
                    status = (status & ~CustomerKeyMatch)
                        | ((value & CustomerKeyMask) == CustomerUnlockKey ? CustomerKeyMatch : 0);
                    break;
                case BootNVRUnlock: bootNVRUnlocked = value == BootNVRUnlockKey; break;
            }
            UpdateInterrupts();
        }

        internal MappedMemory ProgramFlash { get; }

        internal ReadOnlySpan<byte> ReadDataFlash(long offset, int count)
        {
            CheckFlashRead(offset, count, dataFlash: true);
            return data.AsSpan((int)offset, count);
        }

        private static long FlashAddress(long offset, int count, bool dataFlash)
        {
            // The Monitor can access a peripheral directly, bypassing the bus window.
            var size = dataFlash ? DataFlashSize : ProgramFlashSize;
            if(offset < 0 || count < 0 || offset > size - count)
            {
                throw new BusAccessException(BusAccessError.AddressError);
            }
            return dataFlash ? ProgramFlashSize + offset : offset;
        }

        internal void CheckFlashRead(long offset, int count, bool dataFlash = false)
        {
            offset = FlashAddress(offset, count, dataFlash);
            if(count == 0)
            {
                return;
            }
            CheckFlashPower();
            var bank = busyBank;
            if(bank == NoBank || FlashBank(offset) > bank || FlashBank(offset + count - 1) < bank)
            {
                return;
            }
            var bus = machine.GetSystemBus(this);
            // TLib probes a byte at a branch target before raising the instruction BusFault.
            // A data-bus fault from that probe would replace the pending instruction fault.
            if(count == 1 && cpu.OnPossessedThread && bus.TryGetTransactionInitiator(out var initiator)
                && initiator == cpu && (ulong)offset == cpu.PC.RawValue)
            {
                return;
            }
            if(!cpu.DeferFlashCollision(bus, count == sizeof(uint) ? offset : null) && busyBank == bank)
            {
                SignalAccessError();
                throw new BusAccessException(BusAccessError.GenericError);
            }
        }

        private bool CanStageWord(long offset) => (status & Idle) != 0 && (offset & 3) == 0 &&
            (words == 0 || (words == 1 && offset == address + 4));

        private bool TryStageWord(long offset, uint value)
        {
            CheckFlashPower();
            if(!CanStageWord(offset))
            {
                if(cpu.DeferFlashCollision(machine.GetSystemBus(this))) return false;
                // Accounting for the instruction prefix may have completed the command.
                if(!CanStageWord(offset))
                {
                    SignalAccessError();
                    return false;
                }
            }
            if(words == 0)
            {
                address = (int)offset;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(phrase.AsSpan(words * 4), value);
            words++;
            return true;
        }

        internal void StageFlash(long offset, ulong value, int count, bool dataFlash = false)
        {
            offset = FlashAddress(offset, count, dataFlash);
            if(count != sizeof(uint) && count != sizeof(ulong))
            {
                if(!cpu.DeferFlashCollision(machine.GetSystemBus(this))) SignalAccessError();
                return;
            }
            if(TryStageWord(offset, (uint)value) && count == sizeof(ulong))
            {
                TryStageWord(offset + 4, (uint)(value >> 32));
            }
        }

        internal void StageFlash(long offset, ReadOnlySpan<byte> contents, bool dataFlash = false)
        {
            var value = contents.Length switch
            {
                sizeof(uint) => BinaryPrimitives.ReadUInt32LittleEndian(contents),
                sizeof(ulong) => BinaryPrimitives.ReadUInt64LittleEndian(contents),
                _ => 0ul,
            };
            StageFlash(offset, value, contents.Length, dataFlash);
        }

        private void SignalAccessError()
        {
            CheckFlashPower();
            status |= AccessError;
            UpdateInterrupts();
        }

        private void ClearStaging()
        {
            words = 0;
            unlocked = false;
        }

        private static bool IsProgramCommand(uint value) => value is 0x02 or 0x03;
        private static bool IsSectorErase(uint value) => value is 0x10 or 0x11;
        private static bool IsBlockErase(uint value) => value is 0x12 or 0x13;

        private void Launch(byte value)
        {
            var bus = machine.GetSystemBus(this);
            var commandUnlocked = unlocked;
            unlocked = false;
            CheckFlashPower();
            if((status & Idle) == 0)
            {
                status |= AccessError;
                return;
            }
            command = value;
            if(value == 0)
            {
                ClearStaging();
                return;
            }
            var programming = IsProgramCommand(value);
            var sectorErase = IsSectorErase(value);
            var blockErase = IsBlockErase(value);
            // The ME05 DFlash FLM uses 0x12 for EraseChip despite the SVD's main-array annotation.
            var unsupportedDataBlockVerify = value == 0x13 && address >= ProgramFlashSize;
            var loadingKey = value == LoadAESKey;
            var swapping = value == BootSwap;
            var erasingBootNVR = value == EraseNVR && nvrAddress == BootNVRAddress && bootNVRUnlocked;
            var readingNVR = value == ReadNVR;
            var programmingNVR = value == ProgramNVR;
            var inCustomerNVR = nvrAddress >= CustomerNVRStart && nvrAddress < CustomerNVRStart + CustomerNVRSize;
            var erasingCustomerNVR = value == EraseNVR && nvrAddress == CustomerNVRStart;
            var programOrErase = programming || sectorErase || blockErase;
            if(!commandUnlocked || (status & AccessError) != 0 || (programOrErase && words == 0) ||
               (programming && (words != 2 || (address & 7) != 0)) ||
               unsupportedDataBlockVerify ||
               (!programOrErase && !loadingKey && !swapping && !erasingBootNVR && !readingNVR &&
                !programmingNVR && !erasingCustomerNVR))
            {
                status |= AccessError;
                ClearStaging();
                return;
            }

            var bank = NoBank;
            if(loadingKey)
            {
                pendingOffset = AESKeyBytes * (int)((control & AESKeySelectMask) >> AESKeySelectShift);
                bank = programRemapped ? 1 : 0;
            }
            else if(swapping || erasingBootNVR)
            {
                // BOOT_NVR belongs to physical block 1.
                bank = programRemapped ? 0 : 1;
            }
            else if(readingNVR || programmingNVR || erasingCustomerNVR)
            {
                var offset = (long)nvrAddress - nvrBase;
                var inOTP = nvrAddress >= OTPStart && nvrAddress < OTPStart + OTPSize;
                var inAESNVR = nvrAddress < NVRStart + AESKeyBytes * AESKeySlots;
                var size = erasingCustomerNVR ? CustomerNVRSize : NVRPhraseBytes;
                if(nvrImage == null || offset < 0 || (nvrAddress & (NVRPhraseBytes - 1)) != 0 ||
                   offset > nvrImage.Length - size || inAESNVR ||
                   (inCustomerNVR && (status & CustomerKeyMatch) == 0) ||
                   (programmingNVR && !inOTP && !inCustomerNVR))
                {
                    status |= AccessError;
                    ClearStaging();
                    return;
                }
                pendingOffset = (int)offset;
                if(programmingNVR)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(pendingPhrase, nvrData0);
                    BinaryPrimitives.WriteUInt32LittleEndian(pendingPhrase.AsSpan(sizeof(uint)), nvrData1);
                }
                if(inOTP)
                {
                    // OTP and AES NVR share physical block 0 even when its CPU address changes.
                    bank = programRemapped ? 1 : 0;
                }
                else if(inCustomerNVR)
                {
                    bank = programRemapped ? 0 : 1;
                }
            }
            else
            {
                var pflash = address < ProgramFlashSize;
                var sectorSize = pflash ? ProgramSectorSize : DataSectorSize;
                var blockSize = pflash ? ProgramBlockSize : DataFlashSize;
                pendingSize = programming ? phrase.Length : sectorErase ? sectorSize : blockSize;
                pendingOffset = address & ~(pendingSize - 1);
                if((programming || sectorErase) && IsProtected(pendingOffset, pendingSize))
                {
                    status |= AccessError;
                    ClearStaging();
                    return;
                }
                Array.Copy(phrase, pendingPhrase, phrase.Length);
                bank = FlashBank(pendingOffset);
            }
            pendingCustomerErase = erasingCustomerNVR;
            ClearStaging();
            status &= ~(Idle | Done | Fail);
            if(bank != NoBank)
            {
                SetBusyBank(bank);
            }
            // TIMING1 configures pulses, so use the nominal total command time until tuned delays are characterized.
            var nominalProgram = programming || programmingNVR;
            var ticks = loadingKey || readingNVR ? 1
                : nominalProgram || (swapping && !programRemapped) ? NominalProgramTicks
                : Math.Max(1, eraseTiming & 0xffff);
            var (frequency, divider) = OperationClock;
            operationClockDivider = divider;
            operationClockPaused = frequency == 0;
            var cycles = (ulong)ticks * divider;
            if(operationClockPaused)
            {
                timer.RestartPhase();
                timer.SetNextInterval(cycles);
                timer.Enabled = false;
            }
            else
            {
                timer.SetFrequency(frequency);
                timer.StartOneShot(cycles, 0);
            }
            CommandStarted?.Invoke(value);
            if(bus.TryGetCurrentCPU(out var currentCpu) && currentCpu == cpu)
            {
                // End the block after this store so the new deadline bounds the next CPU slice.
                cpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void Complete()
        {
            // A reset or a fresh command can supersede a clock callback already queued by Renode.
            // A qualified loss of supply stops the flash before the synchronized machine reset.
            if((status & Idle) != 0 || operationClockPaused || timer.Enabled || FlashPoweredDown || resetController.PowerLossPending)
            {
                return;
            }
            if(command == LoadAESKey)
            {
                if(hcuNVR == null)
                {
                    status |= Fail;
                    this.Log(LogLevel.Warning, "EFM AES key load requires an HCU NVR image");
                }
                else
                {
                    hcu.LoadHardwareKey(hcuNVR.AsSpan(pendingOffset, AESKeyBytes));
                }
            }
            else if(command == EraseNVR && pendingCustomerErase)
            {
                var erased = new byte[CustomerNVRSize];
                Array.Fill(erased, byte.MaxValue);
                WriteNVR(erased);
            }
            else if(command == BootSwap || command == EraseNVR)
            {
                SaveBootBank(remap: command == BootSwap && !programRemapped);
            }
            else if(command == ReadNVR)
            {
                nvrData0 = BinaryPrimitives.ReadUInt32LittleEndian(nvrImage.AsSpan(pendingOffset));
                nvrData1 = BinaryPrimitives.ReadUInt32LittleEndian(nvrImage.AsSpan(pendingOffset + sizeof(uint)));
            }
            else if(command == ProgramNVR)
            {
                CompleteNVRProgram();
            }
            else
            {
                CompleteFlash();
            }
            SetBusyBank(NoBank);
            status |= Idle | Done;
            UpdateFlashPower();
            UpdateInterrupts();
            power.RecheckLowPower();
        }

        private void CompleteNVRProgram()
        {
            if(BinaryPrimitives.ReadUInt64LittleEndian(nvrImage.AsSpan(pendingOffset, NVRPhraseBytes)) != ulong.MaxValue)
            {
                status |= Fail;
                return;
            }
            WriteNVR(pendingPhrase);
        }

        private void WriteNVR(byte[] bytes)
        {
            try
            {
                WriteBacking(nvrBacking, nvrImage.Length, pendingOffset, bytes);
                bytes.AsSpan().CopyTo(nvrImage.AsSpan(pendingOffset));
            }
            catch(IOException error)
            {
                status |= Fail;
                this.Log(LogLevel.Error, "Unable to write virtual NVR: {0}", error.Message);
            }
        }

        private void VerifyProgramImage()
        {
            if(programBacking == null) return;
            // A cold boot opens this path again. Validate both physical banks once at
            // commit, without reopening the file on every eight-byte program command.
            using var image = new FileStream(programBacking.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if(image.Length != ProgramFlashSize)
            {
                throw new IOException("The PFlash image size changed while the flash profile was open");
            }
            var block = new byte[ProgramBlockSize];
            for(var offset = 0; offset < ProgramFlashSize; offset += ProgramBlockSize)
            {
                image.ReadExactly(block);
                if(!block.AsSpan().SequenceEqual(ProgramFlash.ReadBytes(ImageOffset(offset), ProgramBlockSize)))
                {
                    throw new IOException("The saved PFlash differs from the emulated banks");
                }
            }
        }

        private static void VerifyPersistentArray(FileStream backing, ReadOnlySpan<byte> expected, string name)
        {
            if(backing == null) return;
            using var image = new FileStream(backing.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if(image.Length != expected.Length)
            {
                throw new IOException($"The {name} image size changed while the flash profile was open");
            }
            Span<byte> buffer = stackalloc byte[4096];
            while(!expected.IsEmpty)
            {
                var chunk = buffer[..Math.Min(buffer.Length, expected.Length)];
                image.ReadExactly(chunk);
                if(!chunk.SequenceEqual(expected[..chunk.Length]))
                {
                    throw new IOException($"The saved {name} differs from the emulated data");
                }
                expected = expected[chunk.Length..];
            }
        }

        private void SaveBootBank(bool remap)
        {
            try
            {
                if(bootBacking != null)
                {
                    VerifyProgramImage();
                    // The next boot also restores the firmware journal and the NVR protection masks.
                    VerifyPersistentArray(dataBacking, data, "DFlash");
                    VerifyPersistentArray(nvrBacking, nvrImage, "NVR");
                    var previous = ReadBootBank(bootBacking);
                    // An open stream can outlive its directory entry. A cold boot reads the path.
                    using var saved = new FileStream(bootBacking.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
                    if(!previous.HasValue || ReadBootBank(saved) != previous)
                    {
                        throw new IOException("The boot-bank marker became invalid while the flash profile was open");
                    }
                    WriteBacking(bootBacking, 1, 0, new[] { (byte)(remap ? 'B' : 'A') });
                    if(ReadBootBank(saved) != remap)
                    {
                        WriteBacking(bootBacking, 1, 0, new[] { (byte)(previous.Value ? 'B' : 'A') });
                        throw new IOException("The boot-bank file no longer points to the saved selection");
                    }
                }
                pendingBootRemap = remap;
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                status |= Fail;
                this.Log(LogLevel.Error, "Unable to save the virtual MCU boot bank: {0}", error.Message);
            }
        }

        private void CompleteFlash()
        {
            var pflash = pendingOffset < ProgramFlashSize;
            if(IsProtected(pendingOffset, pendingSize))
            {
                status |= pflash ? AccessError : Fail;
                return;
            }

            var imageOffset = ImageOffset(pendingOffset);
            var updated = pendingSize == phrase.Length ? pendingPhrase : new byte[pendingSize];
            var dataOffset = pendingOffset - ProgramFlashSize;
            if(pendingSize != phrase.Length)
            {
                Array.Fill(updated, byte.MaxValue);
            }
            else
            {
                var existingPhrase = pflash ? ProgramFlash.ReadQuadWord(pendingOffset)
                    : BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(dataOffset));
                // Both program commands check for an erased phrase before changing the array.
                if(existingPhrase != ulong.MaxValue)
                {
                    status |= Fail;
                    return;
                }
            }
            try
            {
                if(pflash)
                {
                    WriteBacking(programBacking, ProgramFlashSize, imageOffset, updated);
                    ProgramFlash.WriteBytes(pendingOffset, updated);
                    InvalidateCode(pendingOffset, pendingSize);
                }
                else
                {
                    WriteBacking(dataBacking, DataFlashSize, dataOffset, updated);
                    updated.CopyTo(data.AsSpan(dataOffset, pendingSize));
                }
            }
            catch(IOException error)
            {
                status |= Fail;
                this.Log(LogLevel.Error, "Unable to write virtual {0}: {1}", pflash ? "PFlash" : "DFlash", error.Message);
            }
        }

        private bool IsProtected(int offset, int count)
        {
            var pflash = offset < ProgramFlashSize;
            var block = pflash ? ImageOffset(offset) / ProgramBlockSize : DataBank;
            var blockSize = pflash ? ProgramBlockSize : DataFlashSize;
            var regionSize = blockSize / 32;
            var first = offset % blockSize / regionSize;
            var last = (offset % blockSize + count - 1) / regionSize;
            for(var region = first; region <= last; region++)
            {
                if((addressProtection[block] & (1u << region)) == 0)
                {
                    return true;
                }
            }
            return false;
        }

        private int ImageOffset(int offset)
            => programRemapped && offset < ProgramFlashSize ? offset ^ ProgramBlockSize : offset;

        private static byte[] LoadFlashImage(string path, bool persistent, ref FileStream backing,
            Func<long, bool> validSize, string sizeError)
        {
            // Read and program the same file even if its directory entry is replaced.
            var access = persistent ? FileAccess.ReadWrite : FileAccess.Read;
            var image = new FileStream(path, FileMode.Open, access, FileShare.Read, bufferSize: 1);
            try
            {
                var size = image.Length;
                if(!validSize(size))
                {
                    throw new ArgumentException(sizeError, nameof(path));
                }
                var contents = new byte[size];
                image.ReadExactly(contents);
                backing?.Dispose();
                backing = persistent ? image : null;
                return contents;
            }
            finally
            {
                if(image != backing)
                {
                    image.Dispose();
                }
            }
        }

        private static void WriteBacking(FileStream stream, int expectedSize, int offset, byte[] contents)
        {
            if(stream != null)
            {
                // A write past a truncated image would silently fill the missing data with zeros.
                if(stream.Length != expectedSize)
                {
                    throw new IOException("The image length changed while the flash profile was open");
                }
                stream.Position = offset;
                stream.Write(contents, 0, contents.Length);
            }
        }

        private void SetBusyBank(int bank)
        {
            SetFlashBankAvailable(busyBank, !flashPowerDownApplied);
            busyBank = bank;
            SetFlashBankAvailable(busyBank, false);
        }

        private bool DeepPowerDownEnabled => (control & DeepPowerDownEnable) != 0;
        // DPD_EN can also be set after DeepSleep entry. Finish the active command before removing power.
        private bool FlashPoweredDown => systemClock.IsPowerDown ||
            (DeepPowerDownEnabled && systemClock.IsDeepSleep && (status & Idle) != 0);

        private bool CanAcknowledgeLowPower()
            => !DeepPowerDownEnabled || power.RequestedMode != YuntuPowerMode.DeepSleep || (status & Idle) != 0;

        private void CheckFlashPower()
        {
            if(FlashPoweredDown)
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
        }

        private void UpdateFlashPower()
        {
            var poweredDown = FlashPoweredDown;
            if(flashPowerDownApplied == poweredDown)
            {
                return;
            }
            flashPowerDownApplied = poweredDown;
            for(var bank = 0; bank <= DataBank; bank++)
            {
                if(bank != busyBank)
                {
                    SetFlashBankAvailable(bank, !poweredDown);
                }
            }
        }

        private void SetFlashBankAvailable(int bank, bool available)
        {
            if(bank == DataBank)
            {
                SetFlashExecutable(ProgramFlashSize, DataFlashSize, available);
            }
            else if(IsProgramBank(bank))
            {
                if(programTrapsInstalled && !nativeProgramWrites)
                {
                    SetFlashExecutable(bank * ProgramBlockSize, ProgramBlockSize, available);
                }
                else
                {
                    cpu.SetMappedMemoryEnabled(ProgramBankRange(bank), available);
                }
            }
        }

        private void SetFlashExecutable(int address, int size, bool enabled)
        {
            cpu.RegisterAccessFlags((ulong)address, (ulong)size, isIoMemory: enabled);
            cpu.FlushTlb();
            if(!enabled)
            {
                InvalidateCode(address, size);
            }
        }

        private void EnsureProgramTraps()
        {
            if(!programTrapsInstalled)
            {
                InstallProgramTraps();
                programTrapsInstalled = true;
            }
        }

        private void OnMachineReset(IMachine _)
        {
            if(programTrapsInstalled)
            {
                InstallProgramTraps();
            }
        }

        private void InstallProgramTraps()
        {
            cpu.SynchronizeFlashStores(ProgramFlashSize + DataFlashSize);
            nativeProgramWrites = cpu.TrySetMappedWritesViaIo(0, ProgramFlashSize);
            if(nativeProgramWrites)
            {
                return;
            }
            // Stock TLib lacks write-only routing. Drop the native mapping before enabling executable I/O.
            cpu.SetMappedMemoryEnabled(new Antmicro.Renode.Core.Range(0, ProgramFlashSize), false);
            SetFlashExecutable(0, ProgramFlashSize, enabled: !flashPowerDownApplied);
        }

        private void ObserveInstructionFault(ulong exception)
        {
            // The native fetch abort bypasses the data bus. At exception entry PC still identifies the failing fetch.
            if(busyBank != NoBank && (exception == BusFaultVector || exception == HardFaultVector)
               && AddressInBank(cpu.PC.RawValue, busyBank)
               && (machine.GetSystemBus(this).ReadDoubleWord(Cfsr) & InstructionBusError) != 0)
            {
                SignalAccessError();
            }
        }

        private (ulong Frequency, uint Divider) OperationClock
        {
            get
            {
                if(systemClock.IsPowerDown)
                {
                    return (0, 1);
                }
                var prescaler = (control & PrescalerMask) >> PrescalerShift;
                // Preserve nominal timing for the undocumented zero divider.
                var (frequency, divider) = systemClock.CoreClock;
                return prescaler == 0 ? (NominalOperationClock, 1u) : (frequency, divider * prescaler);
            }
        }

        private void OnClockChanged()
        {
            UpdateFlashPower();
            UpdateOperationClock();
        }

        private void UpdateOperationClock()
        {
            if((status & Idle) != 0 || (!timer.Enabled && !operationClockPaused))
            {
                return;
            }
            var (frequency, divider) = OperationClock;
            operationClockPaused = frequency == 0;
            if(operationClockPaused)
            {
                timer.Enabled = false;
                return;
            }
            timer.RetimeCountdown(frequency, operationClockDivider, divider);
            operationClockDivider = divider;
            timer.Enabled = true;
        }

        private static int FlashBank(long offset) => offset < ProgramFlashSize ? (int)(offset / ProgramBlockSize) : DataBank;
        private static bool AddressInBank(ulong address, int bank) =>
            address < ProgramFlashSize + DataFlashSize && FlashBank((long)address) == bank;
        private static bool IsProgramBank(int bank) => bank >= 0 && bank < DataBank;
        private static Antmicro.Renode.Core.Range ProgramBankRange(int bank) =>
            new Antmicro.Renode.Core.Range((ulong)bank * ProgramBlockSize, ProgramBlockSize);
        private void InvalidateCode(int offset, int size) =>
            cpu.OrderTranslationBlocksInvalidation(new IntPtr(offset), new IntPtr(offset + size));

        private void UpdateInterrupts()
        {
            IRQ.Set((status & control & Done) != 0);
            ErrorIRQ.Set((status & control & AccessError) != 0);
            ECCIRQ.Set((status & control & ECCErrors) != 0);
        }

        internal const int DataFlashSize = 0x40000;
        internal const int ProgramFlashSize = 0x100000;
        internal const int OTPSize = 0x400;
        private const int ProgramBlockSize = ProgramFlashSize / 2;
        private const int NoBank = -1, DataBank = 2;
        private const uint HardFaultVector = 3, BusFaultVector = 5;
        private const uint Cfsr = 0xe000ed28, InstructionBusError = 1 << 8;
        private const int ProgramSectorSize = 0x800, DataSectorSize = 0x400;
        private const ulong NominalOperationClock = 2000000;
        private const int PrescalerShift = 16;
        private const uint PrescalerMask = 0xff << PrescalerShift;
        private const uint DeepPowerDownEnable = 1u << 31;
        private const int AESKeySelectShift = 24;
        private const uint AESKeySelectMask = (AESKeySlots - 1u) << AESKeySelectShift;
        private const uint PrefetchEnable = 1u << 15, ReadWaitStatesMask = 0xfu << 8;
        private const uint ControlWritableMask = DeepPowerDownEnable | AESKeySelectMask | PrescalerMask
            | PrefetchEnable | ReadWaitStatesMask | AccessError | ECCErrors | Done;
        private const uint ResetProgramTiming = 0x00060012, NominalProgramTicks = 90;
        private const int AESKeyBytes = 32, AESKeySlots = 32;
        private const byte LoadAESKey = 0x20, BootSwap = 0x30, ProgramNVR = 0x40, EraseNVR = 0x41, ReadNVR = 0x42;
        private const int NVRPhraseBytes = 8;
        private const uint NVRStart = 0x10000000, NVREndExclusive = 0x11040400;
        private const uint OTPStart = 0x10010000;
        private const uint BootNVRAddress = 0x10020000;
        private const uint CustomerNVRStart = 0x10030000;
        private const int CustomerNVRSize = 0x400;
        private const uint CustomerProtectionStart = CustomerNVRStart + NVRPhraseBytes, CustomerProtectionTag = 0x5a5a5a5a;
        private const int Control = 0x00;
        private const int Status = 0x04;
        private const int Command = 0x08;
        private const int ProgramTiming = 0x10;
        private const int EraseTiming = 0x14;
        private const int NVRAddress = 0x18, NVRData0 = 0x1c, NVRData1 = 0x20;
        private const int ErrorAddress = 0x30;
        private const int CommandUnlock = 0x200;
        private const int CustomerKey = 0x204;
        // The ME0 SDK writes this register to allow erasing BOOT_NVR.
        private const int BootNVRUnlock = 0x304;
        private const uint UnlockKey = 0xfd9573f5;
        private const uint CustomerKeyMask = 0xffffff, CustomerUnlockKey = 0x4dff32, CustomerKeyMatch = 1 << 13;
        private const uint BootNVRUnlockKey = 0x65fe9a;
        private const uint Idle = 1 << 7;
        private const uint Fail = 1 << 6;
        private const uint AccessError = 1 << 3;
        private const uint UncorrectableError = 1 << 2, CorrectableError = 1 << 1;
        private const uint ECCErrors = UncorrectableError | CorrectableError;
        private const uint Done = 1;
        private const uint ClearableStatus = Done | ECCErrors | AccessError | Fail;
        private const uint BootInfo = 1 << 15;
        private readonly uint[] addressProtection = new uint[3];
        private readonly byte[] data = new byte[DataFlashSize];
        private readonly byte[] phrase = new byte[8];
        private readonly byte[] pendingPhrase = new byte[8];
        private readonly YuntuHCU hcu;
        private readonly YuntuCortexM cpu;
        private readonly YuntuSystemClock systemClock;
        private readonly YuntuPowerController power;
        private readonly YuntuResetController resetController;
        private readonly IMachine machine;
        private readonly YuntuCycleTimer timer;
        private uint operationClockDivider = 1;
        private bool operationClockPaused;
        private FileStream programBacking, dataBacking, bootBacking, nvrBacking;
        private byte[] hcuNVR, nvrImage;
        private uint nvrBase, nvrAddress, nvrData0, nvrData1;
        private uint control, status, command, programTiming, eraseTiming, errorAddress;
        private bool flashPowerDownApplied;
        private bool pendingCustomerErase;
        private int address, words, pendingOffset, pendingSize, busyBank = NoBank;
        private bool? pendingBootRemap;
        private bool unlocked, bootNVRUnlocked, programRemapped, programTrapsInstalled, nativeProgramWrites;
    }

    public sealed class YuntuProgramFlash : IMapped, IMemory
    {
        public YuntuProgramFlash(YuntuEFM efm)
        {
            this.efm = efm;
            memory = efm.ProgramFlash;
        }

        public long Size => YuntuEFM.ProgramFlashSize;
        public IEnumerable<IMappedSegment> MappedSegments => memory.MappedSegments;
        public void Reset() { }

        public byte ReadByte(long offset)
        {
            efm.CheckFlashRead(offset, 1);
            return memory.ReadByte(offset);
        }
        public ushort ReadWord(long offset)
        {
            efm.CheckFlashRead(offset, 2);
            return memory.ReadWord(offset);
        }
        public uint ReadDoubleWord(long offset)
        {
            efm.CheckFlashRead(offset, 4);
            return memory.ReadDoubleWord(offset);
        }
        public ulong ReadQuadWord(long offset)
        {
            efm.CheckFlashRead(offset, 8);
            return memory.ReadQuadWord(offset);
        }
        public byte[] ReadBytes(long offset, int count, IPeripheral context = null)
        {
            efm.CheckFlashRead(offset, count);
            return memory.ReadBytes(offset, count, context);
        }
        public void WriteByte(long offset, byte value) => efm.StageFlash(offset, value, sizeof(byte));
        public void WriteWord(long offset, ushort value) => efm.StageFlash(offset, value, sizeof(ushort));
        public void WriteDoubleWord(long offset, uint value) => efm.StageFlash(offset, value, sizeof(uint));
        public void WriteQuadWord(long offset, ulong value) => efm.StageFlash(offset, value, sizeof(ulong));
        public void WriteBytes(long offset, byte[] array, int index, int count, IPeripheral context = null) =>
            efm.StageFlash(offset, array.AsSpan(index, count));

        private readonly YuntuEFM efm;
        private readonly MappedMemory memory;
    }

    public sealed class YuntuDataFlash : IExecutableIO
    {
        public YuntuDataFlash(YuntuEFM efm)
        {
            this.efm = efm;
        }

        public long Size => YuntuEFM.DataFlashSize;
        public void Reset() { }

        public byte ReadByte(long offset) => efm.ReadDataFlash(offset, 1)[0];
        public ushort ReadWord(long offset) => BinaryPrimitives.ReadUInt16LittleEndian(efm.ReadDataFlash(offset, 2));
        public uint ReadDoubleWord(long offset) => BinaryPrimitives.ReadUInt32LittleEndian(efm.ReadDataFlash(offset, 4));
        public ulong ReadQuadWord(long offset) => BinaryPrimitives.ReadUInt64LittleEndian(efm.ReadDataFlash(offset, 8));
        public byte[] ReadBytes(long offset, int count, IPeripheral context = null) => efm.ReadDataFlash(offset, count).ToArray();
        public void WriteByte(long offset, byte value) => efm.StageFlash(offset, value, sizeof(byte), dataFlash: true);
        public void WriteWord(long offset, ushort value) => efm.StageFlash(offset, value, sizeof(ushort), dataFlash: true);
        public void WriteDoubleWord(long offset, uint value) => efm.StageFlash(offset, value, sizeof(uint), dataFlash: true);
        public void WriteQuadWord(long offset, ulong value) => efm.StageFlash(offset, value, sizeof(ulong), dataFlash: true);
        public void WriteBytes(long offset, byte[] array, int index, int count, IPeripheral context = null) =>
            efm.StageFlash(offset, array.AsSpan(index, count), dataFlash: true);

        private readonly YuntuEFM efm;
    }

    [AllowedTranslations(AllowedTranslation.WordToByte | AllowedTranslation.DoubleWordToByte | AllowedTranslation.QuadWordToByte)]
    public sealed class YuntuOTP : IBytePeripheral, IKnownSize
    {
        public long Size => YuntuEFM.OTPSize;

        public byte ReadByte(long offset) => throw new BusAccessException(BusAccessError.AddressError);
        public void WriteByte(long offset, byte value) => throw new BusAccessException(BusAccessError.AddressError);
        public void Reset() { }
    }
}
