using System.Buffers.Binary;
using System.Security.Cryptography;
using OrbisPkgTool.Pfs;

namespace OrbisPkgTool.Pkg;

// Scope: one image, one chunk and one microchunk, both ranges starting at 0.
// See LibOrbisPkg/PlaygoChunkDat.bt and PS4 Developer Wiki, Playgo-chunk.sha.
internal static class SingleChunkPlayGo
{
    private const int Block = (int)PfsFormat.BlockSize;

    internal static int TableSize(long packageSize)
    {
        if (packageSize <= 0 || packageSize % Block != 0)
            throw new InvalidDataException("PlayGo requires a block-aligned package.");
        return checked((int)(packageSize / Block * 4));
    }

    internal static void CheckMap(byte[] map, long packageSize, long innerSize, bool update)
    {
        uint Word(int at) => BinaryPrimitives.ReadUInt32LittleEndian(map.AsSpan(at));
        ushort Count(int at) => BinaryPrimitives.ReadUInt16LittleEndian(map.AsSpan(at));
        if (map.Length < 256 || !map.AsSpan(0, 4).SequenceEqual("plgo"u8) ||
            Word(16) != map.Length || Count(8) != 1 || Count(10) != 1 || Count(12) != 1)
            throw new InvalidDataException("Expected a single-image, single-chunk PlayGo map.");

        int Range(int field)
        {
            uint at = Word(field);
            if (at < 256 || at > map.Length - 16 || Word(field + 4) != 16)
                throw new InvalidDataException("Invalid PlayGo microchunk table.");
            return (int)at;
        }
        int outer = Range(0xd8), inner = Range(0xf8);
        if (Math.Abs(outer - inner) < 16)
            throw new InvalidDataException("Overlapping PlayGo ranges.");

        void Size(int at, long length)
        {
            const ulong mask = (1UL << 48) - 1;
            var span = map.AsSpan(at, 16);
            if ((BinaryPrimitives.ReadUInt64LittleEndian(span) & mask) != 0 ||
                length <= 0 || (ulong)length > mask)
                throw new InvalidDataException("Unsupported PlayGo extent.");
            ulong previous = BinaryPrimitives.ReadUInt64LittleEndian(span[8..]);
            if (update)
                BinaryPrimitives.WriteUInt64LittleEndian(span[8..], (previous & ~mask) | (ulong)length);
            else if ((previous & mask) != (ulong)length)
                throw new InvalidDataException($"PlayGo size mismatch at 0x{at + 8:X}.");
        }
        Size(outer, packageSize);
        Size(inner, innerSize);
    }

    // Input starts at the outer image. Each table slot is indexed from the package start.
    internal static void Process(Stream input, long offset, long length, byte[] table,
        bool update, CancellationToken token = default)
    {
        if (offset < 0 || offset % Block != 0 || length <= 0 || input.Length - input.Position != length ||
            table.Length != TableSize(checked(offset + length)))
            throw new InvalidDataException("Invalid PlayGo checksum table or image extent.");
        int slot = checked((int)(offset / Block * 4));
        if (table.AsSpan(0, slot).IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException("Expected zero PlayGo prefix.");
        byte[] buffer = new byte[Block];
        Span<byte> digest = stackalloc byte[32];
        for (; slot < table.Length; slot += 4)
        {
            token.ThrowIfCancellationRequested();
            input.ReadExactly(buffer);
            SHA256.HashData(buffer, digest);
            if (update) digest[..4].CopyTo(table.AsSpan(slot));
            else if (!table.AsSpan(slot, 4).SequenceEqual(digest[..4]))
                throw new InvalidDataException($"PlayGo checksum mismatch at package block {slot / 4}.");
        }
    }
}
