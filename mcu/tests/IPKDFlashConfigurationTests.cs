using System;
using System.Buffers.Binary;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;

namespace Antmicro.Renode
{
    public static class IPKDFlashConfigurationTests
    {
        public static void CheckYuntuDFlashConfiguration(this IMachine machine, string directory)
        {
            Environment.ExitCode = 1;
            Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, "original DFlash.bin");
            var image = new byte[256 * 1024];
            Array.Fill(image, byte.MaxValue);
            // CRC16-CCITT with initial value 0xffff over thirty 0x6d bytes is 0x4d7d.
            WritePage(image, 0, 0x4d7c);
            File.WriteAllBytes(source, image);
            var rejected = Path.Combine(directory, "invalid.bin");
            try
            {
                machine.SeedIPKDFlash(source, rejected, true, "popup");
                throw new InvalidOperationException("Accepted a DFlash with only a corrupt F101 record");
            }
            catch(RecoverableException)
            {
                if(File.Exists(rejected))
                    throw new RecoverableException("A rejected F101 record created a destination file");
            }
            CheckFile(source, image);

            var record = WritePage(image, 3 * PageSize, 0x4d7d);
            File.WriteAllBytes(source, image);
            CheckSeed(true, "default", 0x6d, 0x5d, 0xa9, 0x5bcc);
            CheckSeed(true, "banner", 0x65, 0x5d, 0xa9, 0x6f4d);
            CheckSeed(false, "popup", 0x69, 0x6d, 0x6d, 0xdf2d);
            CheckFile(source, image);
            CheckNewResetRecord();
            Console.WriteLine("DFlash F101 settings, CRC and source preservation verified");
            Environment.ExitCode = 0;

            void CheckSeed(bool adas, string warning, byte presentation, byte features, byte lanes, ushort crc)
            {
                var destination = Path.Combine(directory, warning + ".bin");
                machine.SeedIPKDFlash(source, destination, adas, warning);
                var expected = (byte[])image.Clone();
                expected[record + 2] = presentation;
                expected[record + 6] = features;
                expected[record + 7] = lanes;
                BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(record + RecordSize - 2), crc);
                CheckFile(destination, expected);
                try
                {
                    machine.SeedIPKDFlash(source, destination, !adas, "popup");
                    throw new InvalidOperationException("Accepted an existing DFlash destination");
                }
                catch(Exception error) when(error is IOException or RecoverableException)
                {
                    CheckFile(destination, expected);
                }
            }
        }

        private static void CheckNewResetRecord()
        {
            const int size = IPKDFlashJournal.ResetRecordSize;
            const ushort crc = 0x9d0b;
            var before = new byte[IPKDFlashJournal.Size];
            Array.Fill(before, byte.MaxValue);
            WritePage(before, 0, crc, IPKDFlashJournal.ResetRecord, size);
            var after = (byte[])before.Clone();
            var record = WritePage(after, PageSize, crc, IPKDFlashJournal.ResetRecord, size);
            var verified = after.AsSpan(record, size).ToArray();
            if(!IPKDFlashJournal.ContainsNewResetRecord(before, after, verified))
                throw new RecoverableException("A previous copy hid a new active reset record on the next page");

            // Only the unreferenced copy is new. The active record predates the reset.
            before = (byte[])after.Clone();
            verified.CopyTo(after, record - size);
            if(IPKDFlashJournal.ContainsNewResetRecord(before, after, verified))
                throw new RecoverableException("An existing reset record and an orphan payload counted as a new record");
        }

        private static int WritePage(byte[] image, int start, ushort crc, ushort id = 0x12, ushort size = RecordSize)
        {
            var record = start + PageSize - size;
            var page = image.AsSpan(start, PageSize);
            BinaryPrimitives.WriteUInt32LittleEndian(page, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(page[4..], (uint)start);
            BinaryPrimitives.WriteUInt32LittleEndian(page[8..], PageSize);
            BinaryPrimitives.WriteUInt32LittleEndian(page[12..], (uint)(1 + start + PageSize));
            page[16] = 0x81;
            var descriptor = page[32..];
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor, id);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[2..], size);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], (uint)record);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], (uint)(record + size + id));
            descriptor[16] = 0x81;
            Array.Fill(image, (byte)0x6d, record, size - 2);
            BinaryPrimitives.WriteUInt16BigEndian(image.AsSpan(record + size - 2), crc);
            return record;
        }

        private static void CheckFile(string path, byte[] expected)
        {
            if(!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                throw new RecoverableException($"Unexpected DFlash contents in {path}");
        }

        private const int PageSize = 0x2000, RecordSize = 32;
    }
}
