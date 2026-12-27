using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Art
{
    /// <summary>
    /// L5.2 — Bounded, read-only Android DEX metadata reader.
    /// Reads only the 112-byte DEX header with overflow-safe section bounds validation.
    /// Never buffers entire DEX files into RAM on the metadata hot path.
    /// </summary>
    public static class DexMetadataReader
    {
        public const int DexHeaderSize = 112; // 0x70
        private const uint EndianConstant = 0x12345678u;
        private const uint ReverseEndianConstant = 0x78563412u;

        // 112-byte single-DEX header versions (DEX 041 uses a 120-byte container header)
        private static readonly HashSet<string> SupportedDexVersions = new(StringComparer.Ordinal)
        {
            "035", "037", "038", "039", "040"
        };

        public static DexMetadataReport InspectFile(string filePath)
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(filePath))
                return InvalidReport(string.Empty, 0, "DEX file path is empty.", sw);

            if (!File.Exists(filePath))
                return UnknownReport(filePath, 0, $"DEX file does not exist: '{filePath}'.", sw);

            Span<byte> header = stackalloc byte[DexHeaderSize];
            long fileLength;
            int bytesRead;

            try
            {
                using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: DexHeaderSize,
                    FileOptions.SequentialScan);
                fileLength = fs.Length;
                bytesRead = ReadExactUpTo(fs, header);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return UnknownReport(filePath, 0, $"I/O error reading DEX header: {ex.Message}", sw);
            }

            return ParseHeaderSpan(header[..bytesRead], filePath, fileLength, sw);
        }

        public static DexMetadataReport ParseHeaderSpan(ReadOnlySpan<byte> header, string filePath, long fileLength, Stopwatch? sw = null)
        {
            sw ??= Stopwatch.StartNew();
            var diags = new List<string>();

            if (fileLength < DexHeaderSize || header.Length < DexHeaderSize)
            {
                return InvalidReport(filePath, fileLength,
                    $"Truncated DEX file: length={fileLength} B, read={header.Length} B (minimum {DexHeaderSize} B).", sw);
            }

            // 1. Magic: "dex\n" (0x64 0x65 0x78 0x0A) + 3 ASCII digits + '\0'
            if (header[0] != (byte)'d' || header[1] != (byte)'e' || header[2] != (byte)'x' || header[3] != (byte)'\n' || header[7] != 0)
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid DEX magic signature: 0x{header[0]:X2} 0x{header[1]:X2} 0x{header[2]:X2} 0x{header[3]:X2}.", sw);
            }

            string version = Encoding.ASCII.GetString(header.Slice(4, 3));
            if (string.Equals(version, "041", StringComparison.Ordinal))
            {
                return UnsupportedReport(filePath, fileLength, version,
                    "DEX version '041' uses 120-byte container header format, which is not supported by this 112-byte DEX parser.", sw);
            }
            if (!SupportedDexVersions.Contains(version))
            {
                return UnsupportedReport(filePath, fileLength, version,
                    $"Unsupported DEX format version '{version}'.", sw);
            }

            // 2. Endian tag at offset 40 (0x28)
            uint rawEndianLe = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(40, 4));
            bool le;
            uint endianTag;
            if (rawEndianLe == EndianConstant)
            {
                le = true;
                endianTag = EndianConstant;
            }
            else if (rawEndianLe == ReverseEndianConstant)
            {
                le = false;
                endianTag = EndianConstant;
            }
            else
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid DEX endian_tag: 0x{rawEndianLe:X8}.", sw, version);
            }

            uint declaredFileSize = ReadU32(header.Slice(32, 4), le);
            uint headerSize = ReadU32(header.Slice(36, 4), le);
            uint linkSize = ReadU32(header.Slice(44, 4), le);
            uint linkOff = ReadU32(header.Slice(48, 4), le);
            uint mapOff = ReadU32(header.Slice(52, 4), le);

            uint stringIdsSize = ReadU32(header.Slice(56, 4), le);
            uint stringIdsOff = ReadU32(header.Slice(60, 4), le);
            uint typeIdsSize = ReadU32(header.Slice(64, 4), le);
            uint typeIdsOff = ReadU32(header.Slice(68, 4), le);
            uint protoIdsSize = ReadU32(header.Slice(72, 4), le);
            uint protoIdsOff = ReadU32(header.Slice(76, 4), le);
            uint fieldIdsSize = ReadU32(header.Slice(80, 4), le);
            uint fieldIdsOff = ReadU32(header.Slice(84, 4), le);
            uint methodIdsSize = ReadU32(header.Slice(88, 4), le);
            uint methodIdsOff = ReadU32(header.Slice(92, 4), le);
            uint classDefsSize = ReadU32(header.Slice(96, 4), le);
            uint classDefsOff = ReadU32(header.Slice(100, 4), le);
            uint dataSize = ReadU32(header.Slice(104, 4), le);
            uint dataOff = ReadU32(header.Slice(108, 4), le);

            if (headerSize != DexHeaderSize)
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid DEX header_size={headerSize} (expected {DexHeaderSize}).", sw, version);
            }

            if ((ulong)declaredFileSize != (ulong)fileLength)
            {
                return InvalidReport(filePath, fileLength,
                    $"DEX declared file_size={declaredFileSize} does not match actual file length={fileLength}.", sw, version);
            }

            ulong maxLen = declaredFileSize;
            if (!ValidateSection(stringIdsOff, stringIdsSize, 4, maxLen, "string_ids", out string? err) ||
                !ValidateSection(typeIdsOff, typeIdsSize, 4, maxLen, "type_ids", out err) ||
                !ValidateSection(protoIdsOff, protoIdsSize, 12, maxLen, "proto_ids", out err) ||
                !ValidateSection(fieldIdsOff, fieldIdsSize, 8, maxLen, "field_ids", out err) ||
                !ValidateSection(methodIdsOff, methodIdsSize, 8, maxLen, "method_ids", out err) ||
                !ValidateSection(classDefsOff, classDefsSize, 32, maxLen, "class_defs", out err) ||
                !ValidateSection(dataOff, dataSize, 1, maxLen, "data", out err) ||
                !ValidateSection(linkOff, linkSize, 1, maxLen, "link", out err))
            {
                return InvalidReport(filePath, fileLength, err!, sw, version);
            }

            if (mapOff != 0 && (mapOff < DexHeaderSize || mapOff + 4UL > maxLen))
            {
                return InvalidReport(filePath, fileLength,
                    $"DEX map_off={mapOff} is out of bounds (max={maxLen}).", sw, version);
            }

            sw.Stop();
            return new DexMetadataReport(
                Status: DexVerificationStatus.Valid,
                FilePath: filePath,
                FileSizeBytes: fileLength,
                DexVersion: version,
                DeclaredFileSize: declaredFileSize,
                HeaderSize: headerSize,
                EndianTag: endianTag,
                IsLittleEndian: le,
                StringIdsCount: stringIdsSize,
                TypeIdsCount: typeIdsSize,
                ProtoIdsCount: protoIdsSize,
                FieldIdsCount: fieldIdsSize,
                MethodIdsCount: methodIdsSize,
                ClassDefsCount: classDefsSize,
                DataSize: dataSize,
                DataOffset: dataOff,
                MapOffset: mapOff,
                RuntimeLoadVerified: false, // Static metadata check never claims ART runtime load
                Diagnostics: diags.AsReadOnly(),
                ParseDurationMs: sw.ElapsedMilliseconds);
        }

        private static bool ValidateSection(
            uint offset,
            uint count,
            uint itemBytes,
            ulong fileSize,
            string sectionName,
            out string? error)
        {
            error = null;
            if (count == 0)
            {
                if (offset <= fileSize) return true;
                error = $"DEX section '{sectionName}' offset={offset} exceeds file_size={fileSize}.";
                return false;
            }

            if (offset < DexHeaderSize)
            {
                error = $"DEX section '{sectionName}' offset={offset} overlaps 112-byte header.";
                return false;
            }

            ulong byteLen;
            try
            {
                byteLen = checked((ulong)count * (ulong)itemBytes);
            }
            catch (OverflowException)
            {
                error = $"Integer overflow computing DEX section '{sectionName}' size ({count} * {itemBytes}).";
                return false;
            }

            if (offset > fileSize || byteLen > fileSize - offset)
            {
                error = $"DEX section '{sectionName}' [{offset}..+{byteLen}] exceeds file_size={fileSize}.";
                return false;
            }

            return true;
        }

        private static int ReadExactUpTo(FileStream fs, Span<byte> buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = fs.Read(buffer[total..]);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static uint ReadU32(ReadOnlySpan<byte> s, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);

        private static DexMetadataReport InvalidReport(string path, long size, string msg, Stopwatch sw, string? ver = null)
        {
            sw.Stop();
            return new DexMetadataReport(
                DexVerificationStatus.Invalid, path, size, ver, 0, 0, 0, true,
                0, 0, 0, 0, 0, 0, 0, 0, 0, false, new[] { msg }, sw.ElapsedMilliseconds);
        }

        private static DexMetadataReport UnsupportedReport(string path, long size, string? ver, string msg, Stopwatch sw)
        {
            sw.Stop();
            return new DexMetadataReport(
                DexVerificationStatus.Unsupported, path, size, ver, 0, 0, 0, true,
                0, 0, 0, 0, 0, 0, 0, 0, 0, false, new[] { msg }, sw.ElapsedMilliseconds);
        }

        private static DexMetadataReport UnknownReport(string path, long size, string msg, Stopwatch sw)
        {
            sw.Stop();
            return new DexMetadataReport(
                DexVerificationStatus.Unknown, path, size, null, 0, 0, 0, true,
                0, 0, 0, 0, 0, 0, 0, 0, 0, false, new[] { msg }, sw.ElapsedMilliseconds);
        }
    }
}

