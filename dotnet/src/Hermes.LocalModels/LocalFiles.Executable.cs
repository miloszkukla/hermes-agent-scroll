using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels;

internal static partial class LocalFiles
{
    private static void CheckExecutable(SafeFileHandle file, long length)
    {
        var header = new byte[64];
        if (length >= header.Length && ReadAt(file, header, header.Length, 0) == header.Length)
        {
            if (OperatingSystem.IsLinux() && ElfHeader(header)) return;
            if (OperatingSystem.IsWindows() && header.AsSpan().StartsWith("MZ"u8))
            {
                var offset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(60));
                if (offset >= 64 && offset <= length - 24 && ReadAt(file, header, 24, offset) == 24 && PeHeader(header))
                    return;
            }
            if (OperatingSystem.IsMacOS() && (MachHeader(header) || UniversalMach(file, header, length))) return;
        }
        throw new InvalidDataException("Choose a native llama-server executable for this operating system.");
    }

    internal static bool ElfHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 64 && header.StartsWith("\u007fELF"u8) && header[4] == 2 && header[5] == 1 && header[6] == 1 &&
        BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) is 2 or 3 &&
        BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) is 62 or 183 &&
        BinaryPrimitives.ReadUInt64LittleEndian(header[24..]) != 0;

    internal static bool PeHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 24 && header.StartsWith("PE\0\0"u8) &&
        BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) is 0x14C or 0x8664 or 0xAA64 &&
        (BinaryPrimitives.ReadUInt16LittleEndian(header[22..]) & 0x2002) == 2; // executable, no DLL

    internal static bool MachHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 32 && BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xFEEDFACF &&
        BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) is 0x01000007 or 0x0100000C &&
        BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) == 2; // MH_EXECUTE

    private static bool UniversalMach(SafeFileHandle file, byte[] header, long length)
    {
        var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (magic is not (0xCAFEBABE or 0xCAFEBABF)) return false;
        int recordSize = magic == 0xCAFEBABE ? 20 : 32;
        var count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        if (count is 0 or > 64 || 8 + count * recordSize > length) return false;
        for (var index = 0; index < count; index++)
        {
            if (ReadAt(file, header, recordSize, 8 + index * recordSize) != recordSize) return false;
            long offset = recordSize == 20 ? BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)) :
                BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
            long size = recordSize == 20 ? BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12)) :
                BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(16));
            if (offset < 8 + count * recordSize || size < 32 || size > length - offset) return false;
            if (ReadAt(file, header, 32, offset) == 32 && MachHeader(header)) return true;
        }
        return false;
    }
}
