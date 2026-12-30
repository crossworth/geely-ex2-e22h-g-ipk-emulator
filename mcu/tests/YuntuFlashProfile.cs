using System;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Memory;

namespace Antmicro.Renode
{
    internal static class YuntuFlashProfile
    {
        public static void Create(string directory, string profile, bool startsInBankB)
        {
            Directory.CreateDirectory(profile);
            File.Copy(Path.Combine(directory, "pflash.bin"), Path.Combine(profile, "pflash.bin"));
            var data = Path.Combine(directory, "dflash.bin");
            File.Copy(data, Path.Combine(profile, "dflash.bin"));
            File.Copy(data, DFlashReference(profile));
            File.WriteAllText(Path.Combine(profile, "mcu-boot-bank"), startsInBankB ? "B" : "A");
        }

        public static void Load(IMachine machine, string profile, bool expectedBankB)
        {
            var efm = (YuntuEFM)machine["sysbus.efm"];
            efm.LoadFlashProfile(Path.Combine(profile, "pflash.bin"), Path.Combine(profile, "dflash.bin"),
                Path.Combine(profile, "mcu-boot-bank"));
            CheckBootBank(machine, expectedBankB);
            CheckDFlash(machine, File.ReadAllBytes(DFlashReference(profile)),
                "The reopened DFlash differs from the last verified image including the firmware journal");
        }

        public static void CheckBootBank(IMachine machine, bool bankB)
        {
            const uint flashIdle = 1 << 7, bootInfo = 1 << 15;
            const ulong efmStatus = 0x40010004;
            if(machine.SystemBus.ReadDoubleWord(efmStatus) != (flashIdle | (bankB ? bootInfo : 0)))
            {
                throw new RecoverableException("The reopened profile did not map the last committed boot bank");
            }
        }

        public static void CheckFiles(IMachine machine, string directory, string profile, byte[] expected, bool bankB,
            byte[] expectedDFlash = null, bool allowJournal = true)
        {
            var bank = File.ReadAllBytes(Path.Combine(profile, "mcu-boot-bank"));
            if(bank.Length != 1 || bank[0] != (bankB ? 'B' : 'A'))
            {
                throw new RecoverableException("Unexpected boot bank in the persisted profile");
            }
            if(!File.ReadAllBytes(Path.Combine(profile, "pflash.bin")).AsSpan().SequenceEqual(expected))
            {
                throw new RecoverableException("The persisted PFlash differs from the expected physical bank contents");
            }

            // Journal writes can differ from the input dump but must survive a cold reopen.
            const int journalEnd = 0x10000;
            var offset = allowJournal ? journalEnd : 0;
            expectedDFlash ??= File.ReadAllBytes(Path.Combine(directory, "dflash.bin"));
            var saved = File.ReadAllBytes(Path.Combine(profile, "dflash.bin"));
            if(!saved.AsSpan(offset).SequenceEqual(expectedDFlash.AsSpan(offset)))
            {
                throw new RecoverableException($"Unexpected persisted DFlash contents from offset 0x{offset:x}");
            }
            CheckDFlash(machine, saved, "The saved DFlash differs from the emulated array including the firmware journal");
            File.WriteAllBytes(DFlashReference(profile), saved);
        }

        private static string DFlashReference(string profile) => Path.Combine(profile, "expected-dflash.bin");

        private static void CheckDFlash(IMachine machine, byte[] expected, string message)
        {
            var flash = (YuntuDataFlash)machine["sysbus.dataFlash"];
            if(!flash.ReadBytes(0, (int)flash.Size).AsSpan().SequenceEqual(expected))
            {
                throw new RecoverableException(message);
            }
        }
    }
}
