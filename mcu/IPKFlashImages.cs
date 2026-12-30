using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode
{
    public static class IPKFlashImages
    {
        public static void SeedIPKDFlash(this IMachine machine, string source, string destination, bool adasScene, string overspeedWarning)
        {
            var warning = overspeedWarning switch
            {
                "default" => 0,
                "banner" => 1,
                "popup" => 2,
                _ => throw new RecoverableException("Expected default, banner or popup for the overspeed warning"),
            };
            var image = File.ReadAllBytes(source);
            if(image.Length != YuntuEFM.DataFlashSize)
            {
                throw new RecoverableException("Invalid YTM32B1ME0 DFlash image size");
            }

            IPKDFlashJournal.Configure(image, adasScene, warning);
            WriteNewImage(destination, image);
        }

        public static void SeedIPKNVR(this IMachine machine, string source, string destination)
            => WriteNewImage(destination, File.ReadAllBytes(source));

        private static void WriteNewImage(string destination, byte[] image)
        {
            var staged = Path.Combine(Path.GetDirectoryName(destination), Path.GetRandomFileName());
            var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write);
            try
            {
                using(stream)
                {
                    stream.Write(image);
                }
                File.Move(staged, destination);
            }
            finally
            {
                File.Delete(staged);
            }
        }
    }

    public static class IPKDFlashJournal
    {
        public const int Size = PageCount * PageSize;
        public const ushort ResetRecord = 0x15;
        public const int ResetRecordSize = 64;

        public static bool ContainsNewResetRecord(byte[] before, byte[] after, byte[] verified)
        {
            foreach(var offset in ValidRecords(after, ResetRecord, ResetRecordSize))
            {
                if(after.AsSpan(offset, ResetRecordSize).SequenceEqual(verified) &&
                   !before.AsSpan(offset, ResetRecordSize).SequenceEqual(verified))
                {
                    return true;
                }
            }
            return false;
        }

        internal static void Configure(byte[] image, bool adasScene, int warning)
        {
            var records = ValidRecords(image, F101Record, F101Size);
            if(records.Count == 0)
            {
                throw new RecoverableException("No valid F101 record found in the MCU DFlash");
            }
            foreach(var offset in records)
            {
                var record = image.AsSpan(offset, F101Size);
                var payload = record[..^2];
                if(adasScene)
                {
                    // F101 selectors 0x35 (ACC), 0x37 (SLIF) and 0x39 (lanes).
                    payload[6] = (byte)((payload[6] & ~0x38) | 0x18);
                    payload[7] = (byte)((payload[7] & ~0xcc) | 0x88);
                }
                if(warning != 0)
                {
                    // F101 selector 0x29 controls the warning presentation.
                    payload[2] = (byte)((payload[2] & ~0x0c) | (warning << 2));
                }
                BinaryPrimitives.WriteUInt16BigEndian(record[payload.Length..], Checksum(payload));
            }
        }

        private static List<int> ValidRecords(byte[] image, ushort recordId, int recordSize)
        {
            var records = new List<int>();
            for(var start = 0; start < Size; start += PageSize)
            {
                var page = image.AsSpan(start, PageSize);
                var sequence = BinaryPrimitives.ReadUInt32LittleEndian(page);
                if(BinaryPrimitives.ReadUInt32LittleEndian(page[4..]) != start ||
                   BinaryPrimitives.ReadUInt32LittleEndian(page[8..]) != PageSize ||
                   BinaryPrimitives.ReadUInt32LittleEndian(page[12..]) != (long)sequence + start + PageSize ||
                   !IsActive(page))
                {
                    continue;
                }

                // Descriptors grow up from the page header, payloads down from the end of the page.
                var limit = start + PageSize;
                for(var offset = start + DescriptorSize; offset + DescriptorSize <= limit; offset += DescriptorSize)
                {
                    var descriptor = image.AsSpan(offset, DescriptorSize);
                    var id = BinaryPrimitives.ReadUInt16LittleEndian(descriptor);
                    if(id == ushort.MaxValue) break;
                    var length = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[2..]);
                    var address = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]);
                    var check = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[8..]);
                    if(address < offset + DescriptorSize || (long)address + length > limit ||
                       (check & 0x7fffffff) != address + length + id + (check >> 31))
                    {
                        break;
                    }
                    limit = (int)address;
                    if(id != recordId || length != recordSize || !IsActive(descriptor)) continue;
                    var record = image.AsSpan(limit, length);
                    var payload = record[..^2];
                    if(BinaryPrimitives.ReadUInt16BigEndian(record[payload.Length..]) == Checksum(payload))
                    {
                        records.Add(limit);
                    }
                }
            }
            return records;
        }

        private static ushort Checksum(ReadOnlySpan<byte> payload)
        {
            var crc = new CRCEngine(CRCPolynomial.CRC16_CCITT, reflectInput: false, reflectOutput: false);
            crc.RawValue = ushort.MaxValue;
            crc.Update(payload.ToArray());
            return (ushort)crc.RawValue;
        }

        private static bool IsActive(ReadOnlySpan<byte> entry) => entry[16] == 0x81 && entry[24] == 0xff;

        private const int PageCount = 4, PageSize = 0x2000, DescriptorSize = 32;
        private const ushort F101Record = 0x12;
        private const int F101Size = 32;
    }
}
