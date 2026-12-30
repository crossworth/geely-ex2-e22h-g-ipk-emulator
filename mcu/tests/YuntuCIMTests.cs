using System;
using System.Buffers.Binary;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode
{
    public static class YuntuCIMTests
    {
        public static void CheckYuntuCIMUIDReload(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var cim = (YuntuChipIntegration)machine["sysbus.cim"];
            var path = TemporaryFilesManager.Instance.GetTemporaryFile("CIM identity.bin");
            var original = Convert.FromHexString("FFEEDDCCBBAA99887766554433221100");
            var replacement = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
            File.WriteAllBytes(path, original);
            cim.LoadUID(path);
            CheckUID(original);
            File.WriteAllBytes(path, replacement);
            cim.LoadUID(path);
            CheckUID(replacement);

            foreach(var length in new[] { replacement.Length - 1, replacement.Length + 1 })
            {
                File.WriteAllBytes(path, new byte[length]);
                try
                {
                    cim.LoadUID(path);
                    throw new RecoverableException($"CIM accepted a {length}-byte UID");
                }
                catch(ArgumentException error) when(error.ParamName == "path")
                {
                    CheckUID(replacement);
                }
            }

            machine.CheckYuntuCIMIdentity(hasUID: true);
            Console.WriteLine("CIM UID reload preserves the last valid identity across rejected images and resets");

            void CheckUID(byte[] expected)
            {
                const uint uid0 = 0x4007b048;
                for(var offset = 0; offset < expected.Length; offset += sizeof(uint))
                {
                    var word = BinaryPrimitives.ReadUInt32LittleEndian(expected.AsSpan(offset));
                    var actual = machine.SystemBus.ReadDoubleWord(uid0 + (uint)offset);
                    if(actual != word)
                    {
                        throw new RecoverableException($"CIM UID{offset / sizeof(uint)}: expected 0x{word:x8}, got 0x{actual:x8}");
                    }
                }
            }
        }
    }
}
