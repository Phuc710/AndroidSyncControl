using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace AndroidSyncControl.Infrastructure.NativeRuntime
{
    /// <summary>
    /// L5.1 — Bounded, read-only ELF32/ELF64 metadata reader.
    /// Reads at most 64 bytes from the file header with explicit integer-overflow and bounds validation.
    /// Never loads entire binaries into RAM and never executes inspected artifacts.
    /// </summary>
    public static class ElfMetadataReader
    {
        private const int Elf32HeaderSize = 52;
        private const int Elf64HeaderSize = 64;
        private const int Elf32PhdrMinSize = 32;
        private const int Elf64PhdrMinSize = 56;
        private const int Elf32ShdrMinSize = 40;
        private const int Elf64ShdrMinSize = 64;

        public static ElfMetadataReport InspectFile(string filePath)
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(filePath))
                return InvalidReport(string.Empty, 0, "File path is empty.", sw);

            if (!File.Exists(filePath))
                return UnknownReport(filePath, 0, $"File does not exist: '{filePath}'.", sw);

            Span<byte> header = stackalloc byte[Elf64HeaderSize];
            long fileLength;
            int bytesRead;

            try
            {
                using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: Elf64HeaderSize,
                    FileOptions.SequentialScan);
                fileLength = fs.Length;
                bytesRead = ReadExactUpTo(fs, header);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return UnknownReport(filePath, 0, $"I/O error reading ELF header: {ex.Message}", sw);
            }

            return ParseHeaderSpan(header[..bytesRead], filePath, fileLength, sw);
        }

        public static ElfMetadataReport ParseHeaderSpan(ReadOnlySpan<byte> header, string filePath, long fileLength, Stopwatch? sw = null)
        {
            sw ??= Stopwatch.StartNew();
            var diags = new List<string>();

            if (fileLength < Elf32HeaderSize || header.Length < 16)
            {
                return InvalidReport(filePath, fileLength,
                    $"Truncated ELF file: length={fileLength} bytes, headerRead={header.Length} bytes (minimum {Elf32HeaderSize}).", sw);
            }

            // 1. Magic: 0x7F 'E' 'L' 'F'
            if (header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F')
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid ELF magic: 0x{header[0]:X2} 0x{header[1]:X2} 0x{header[2]:X2} 0x{header[3]:X2}.", sw);
            }

            // 2. Class: ELFCLASS32 (1) or ELFCLASS64 (2)
            ElfClass elfClass = header[4] switch
            {
                1 => ElfClass.Elf32,
                2 => ElfClass.Elf64,
                _ => ElfClass.Unknown,
            };
            if (elfClass == ElfClass.Unknown)
            {
                return UnsupportedReport(filePath, fileLength, ElfClass.Unknown, ElfByteOrder.Unknown,
                    $"Unsupported ELF class (EI_CLASS={header[4]}).", sw);
            }

            // 3. Byte order: ELFDATA2LSB (1) or ELFDATA2MSB (2)
            ElfByteOrder byteOrder = header[5] switch
            {
                1 => ElfByteOrder.LittleEndian,
                2 => ElfByteOrder.BigEndian,
                _ => ElfByteOrder.Unknown,
            };
            if (byteOrder == ElfByteOrder.Unknown)
            {
                return UnsupportedReport(filePath, fileLength, elfClass, ElfByteOrder.Unknown,
                    $"Unsupported ELF data encoding (EI_DATA={header[5]}).", sw);
            }

            // 4. EI_VERSION must be EV_CURRENT (1)
            if (header[6] != 1)
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid ELF ident version (EI_VERSION={header[6]}).", sw, elfClass, byteOrder);
            }

            int requiredHeaderSize = elfClass == ElfClass.Elf64 ? Elf64HeaderSize : Elf32HeaderSize;
            if (header.Length < requiredHeaderSize || fileLength < requiredHeaderSize)
            {
                return InvalidReport(filePath, fileLength,
                    $"Truncated {elfClass} header: length={fileLength}, read={header.Length}, required={requiredHeaderSize}.",
                    sw, elfClass, byteOrder);
            }

            bool le = byteOrder == ElfByteOrder.LittleEndian;
            ushort eTypeRaw = ReadU16(header[16..18], le);
            ushort eMachine = ReadU16(header[18..20], le);
            uint eVersion = ReadU32(header[20..24], le);

            if (eVersion != 1)
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid ELF header version (e_version={eVersion}).", sw, elfClass, byteOrder);
            }

            ElfFileType fileType = eTypeRaw switch
            {
                1 => ElfFileType.Relocatable,
                2 => ElfFileType.Executable,
                3 => ElfFileType.SharedObject,
                4 => ElfFileType.Core,
                _ => ElfFileType.Unknown,
            };

            string? mappedAbi = MapMachineToAndroidAbi(eMachine, elfClass);
            if (mappedAbi is null)
                diags.Add($"Unsupported or non-Android ELF machine architecture: e_machine={eMachine} ({elfClass}).");

            ulong eEntry, ePhoff, eShoff;
            ushort eEhsize, ePhentsize, ePhnum, eShentsize, eShnum, eShstrndx;

            if (elfClass == ElfClass.Elf64)
            {
                eEntry = ReadU64(header[24..32], le);
                ePhoff = ReadU64(header[32..40], le);
                eShoff = ReadU64(header[40..48], le);
                eEhsize = ReadU16(header[52..54], le);
                ePhentsize = ReadU16(header[54..56], le);
                ePhnum = ReadU16(header[56..58], le);
                eShentsize = ReadU16(header[58..60], le);
                eShnum = ReadU16(header[60..62], le);
                eShstrndx = ReadU16(header[62..64], le);
            }
            else
            {
                eEntry = ReadU32(header[24..28], le);
                ePhoff = ReadU32(header[28..32], le);
                eShoff = ReadU32(header[32..36], le);
                eEhsize = ReadU16(header[40..42], le);
                ePhentsize = ReadU16(header[42..44], le);
                ePhnum = ReadU16(header[44..46], le);
                eShentsize = ReadU16(header[46..48], le);
                eShnum = ReadU16(header[48..50], le);
                eShstrndx = ReadU16(header[50..52], le);
            }

            if (eEhsize < requiredHeaderSize)
            {
                return InvalidReport(filePath, fileLength,
                    $"Invalid ELF header size e_ehsize={eEhsize} (minimum {requiredHeaderSize}).", sw, elfClass, byteOrder);
            }

            ulong uFileLength = (ulong)fileLength;

            // Overflow-safe program header table bounds validation
            if (ePhnum > 0)
            {
                int minPhdr = elfClass == ElfClass.Elf64 ? Elf64PhdrMinSize : Elf32PhdrMinSize;
                if (ePhentsize < minPhdr)
                {
                    return InvalidReport(filePath, fileLength,
                        $"Invalid program header entry size e_phentsize={ePhentsize} (minimum {minPhdr}).", sw, elfClass, byteOrder);
                }

                if (!TryMultiplyAndAddWithinBounds(ePhoff, ePhentsize, ePhnum, uFileLength, out string? boundsErr))
                {
                    return InvalidReport(filePath, fileLength,
                        $"Program header table out of bounds or overflow: {boundsErr}", sw, elfClass, byteOrder);
                }
            }

            // Overflow-safe section header table bounds validation
            if (eShnum > 0)
            {
                int minShdr = elfClass == ElfClass.Elf64 ? Elf64ShdrMinSize : Elf32ShdrMinSize;
                if (eShentsize < minShdr)
                {
                    return InvalidReport(filePath, fileLength,
                        $"Invalid section header entry size e_shentsize={eShentsize} (minimum {minShdr}).", sw, elfClass, byteOrder);
                }

                if (!TryMultiplyAndAddWithinBounds(eShoff, eShentsize, eShnum, uFileLength, out string? boundsErr))
                {
                    return InvalidReport(filePath, fileLength,
                        $"Section header table out of bounds or overflow: {boundsErr}", sw, elfClass, byteOrder);
                }

                if (eShstrndx != 0 && eShstrndx != 0xFFFF && eShstrndx >= eShnum)
                {
                    return InvalidReport(filePath, fileLength,
                        $"Section string table index e_shstrndx={eShstrndx} >= e_shnum={eShnum}.", sw, elfClass, byteOrder);
                }
            }

            ElfVerificationStatus status = mappedAbi is not null
                ? ElfVerificationStatus.Valid
                : ElfVerificationStatus.Unsupported;

            bool isValidSharedLib = status == ElfVerificationStatus.Valid &&
                                    fileType == ElfFileType.SharedObject &&
                                    byteOrder == ElfByteOrder.LittleEndian;

            if (fileType == ElfFileType.SharedObject && byteOrder != ElfByteOrder.LittleEndian)
                diags.Add($"Shared library has non-little-endian byte order ({byteOrder}), unsupported on standard Android ABIs.");

            sw.Stop();
            return new ElfMetadataReport(
                Status: status,
                FilePath: filePath,
                FileSizeBytes: fileLength,
                ElfClass: elfClass,
                ByteOrder: byteOrder,
                FileType: fileType,
                MachineCode: eMachine,
                MappedAbi: mappedAbi,
                HeaderVersion: eVersion,
                EntryPoint: eEntry,
                ProgramHeaderOffset: ePhoff,
                ProgramHeaderEntrySize: ePhentsize,
                ProgramHeaderCount: ePhnum,
                SectionHeaderOffset: eShoff,
                SectionHeaderEntrySize: eShentsize,
                SectionHeaderCount: eShnum,
                IsValidSharedLibrary: isValidSharedLib,
                Diagnostics: diags.AsReadOnly(),
                ParseDurationMs: sw.ElapsedMilliseconds);
        }

        internal static bool TryMultiplyAndAddWithinBounds(
            ulong offset,
            ushort entrySize,
            ushort entryCount,
            ulong fileLength,
            out string? error)
        {
            error = null;
            ulong totalSize;
            try
            {
                totalSize = checked((ulong)entrySize * (ulong)entryCount);
            }
            catch (OverflowException)
            {
                error = $"integer overflow computing {entrySize} * {entryCount}.";
                return false;
            }

            if (offset > fileLength || totalSize > fileLength - offset)
            {
                error = $"offset={offset} + tableSize={totalSize} exceeds fileLength={fileLength}.";
                return false;
            }

            return true;
        }

        private static string? MapMachineToAndroidAbi(ushort eMachine, ElfClass elfClass)
        {
            return (eMachine, elfClass) switch
            {
                (62, ElfClass.Elf64) => "x86_64",       // EM_X86_64
                (183, ElfClass.Elf64) => "arm64-v8a",   // EM_AARCH64
                (3, ElfClass.Elf32) => "x86",           // EM_386
                (40, ElfClass.Elf32) => "armeabi-v7a",  // EM_ARM
                (243, ElfClass.Elf64) => "riscv64",     // EM_RISCV
                _ => null,
            };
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

        private static ushort ReadU16(ReadOnlySpan<byte> s, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);

        private static uint ReadU32(ReadOnlySpan<byte> s, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);

        private static ulong ReadU64(ReadOnlySpan<byte> s, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(s) : BinaryPrimitives.ReadUInt64BigEndian(s);

        private static ElfMetadataReport InvalidReport(
            string path, long size, string msg, Stopwatch sw,
            ElfClass cls = ElfClass.Unknown, ElfByteOrder order = ElfByteOrder.Unknown)
        {
            sw.Stop();
            return new ElfMetadataReport(
                ElfVerificationStatus.Invalid, path, size, cls, order, ElfFileType.Unknown,
                0, null, 0, 0, 0, 0, 0, 0, 0, 0, false, new[] { msg }, sw.ElapsedMilliseconds);
        }

        private static ElfMetadataReport UnsupportedReport(
            string path, long size, ElfClass cls, ElfByteOrder order, string msg, Stopwatch sw)
        {
            sw.Stop();
            return new ElfMetadataReport(
                ElfVerificationStatus.Unsupported, path, size, cls, order, ElfFileType.Unknown,
                0, null, 0, 0, 0, 0, 0, 0, 0, 0, false, new[] { msg }, sw.ElapsedMilliseconds);
        }

        private static ElfMetadataReport UnknownReport(string path, long size, string msg, Stopwatch sw)
        {
            sw.Stop();
            return new ElfMetadataReport(
                ElfVerificationStatus.Unknown, path, size, ElfClass.Unknown, ElfByteOrder.Unknown, ElfFileType.Unknown,
                0, null, 0, 0, 0, 0, 0, 0, 0, 0, false, new[] { msg }, sw.ElapsedMilliseconds);
        }
    }
}
