// C# adaptation of blast.c by Mark Adler, zlib v1.3.1, contrib/blast.
// Copyright (C) 2003, 2012, 2013 Mark Adler.
// This is an altered version. See THIRD-PARTY-NOTICES.txt for the license.
namespace GhostStage.Core;

internal static class PkwareBlast
{
    private const int MaxBits = 13;
    private static readonly Huffman Literal = new([
        11, 124, 8, 7, 28, 7, 188, 13, 76, 4, 10, 8, 12, 10, 12, 10, 8, 23, 8,
        9, 7, 6, 7, 8, 7, 6, 55, 8, 23, 24, 12, 11, 7, 9, 11, 12, 6, 7, 22, 5,
        7, 24, 6, 11, 9, 6, 7, 22, 7, 11, 38, 7, 9, 8, 25, 11, 8, 11, 9, 12,
        8, 12, 5, 38, 5, 38, 5, 11, 7, 5, 6, 21, 6, 10, 53, 8, 7, 24, 10, 27,
        44, 253, 253, 253, 252, 252, 252, 13, 12, 45, 12, 45, 12, 61, 12, 45, 44, 173]);
    private static readonly Huffman Length = new([2, 35, 36, 53, 38, 23]);
    private static readonly Huffman Distance = new([2, 20, 53, 230, 247, 151, 248]);
    private static readonly int[] BaseLength = [3, 2, 4, 5, 6, 7, 8, 9, 10, 12, 16, 24, 40, 72, 136, 264];
    private static readonly int[] ExtraLength = [0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];

    public static void Decode(ReadOnlySpan<byte> source, Span<byte> output)
    {
        var bits = new BitReader(source);
        int literals = bits.Read(8), dictionary = bits.Read(8);
        if (literals > 1 || dictionary is < 4 or > 6) throw new InvalidDataException("Invalid PKWARE block header.");
        int next = 0;
        while (true)
        {
            if (bits.Read(1) == 0)
            {
                if (next == output.Length) throw new InvalidDataException("PKWARE block exceeds its declared length.");
                output[next++] = (byte)(literals == 0 ? bits.Read(8) : Literal.Decode(ref bits));
                continue;
            }
            int symbol = Length.Decode(ref bits);
            int length = BaseLength[symbol] + bits.Read(ExtraLength[symbol]);
            if (length == 519) break;
            int extra = length == 2 ? 2 : dictionary;
            int distance = (Distance.Decode(ref bits) << extra) + bits.Read(extra) + 1;
            if (distance > next || length > output.Length - next) throw new InvalidDataException("Invalid PKWARE back-reference.");
            int start = next - distance;
            for (int i = 0; i < length; i++) output[next++] = output[start + i];
        }
        if (next != output.Length || bits.RemainingBytes != 0) throw new InvalidDataException("PKWARE block length mismatch.");
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> source;
        private int offset, buffer, available;
        public BitReader(ReadOnlySpan<byte> source) => this.source = source;
        public int RemainingBytes => source.Length - offset;

        public int Read(int count)
        {
            while (available < count)
            {
                if (offset == source.Length) throw new EndOfStreamException("Truncated PKWARE block.");
                buffer |= source[offset++] << available;
                available += 8;
            }
            int value = buffer & ((1 << count) - 1);
            buffer >>= count;
            available -= count;
            return value;
        }
    }

    private sealed class Huffman
    {
        private readonly int[] counts = new int[MaxBits + 1];
        private readonly int[] symbols;

        public Huffman(byte[] repeats)
        {
            var lengths = new List<int>();
            foreach (int repeat in repeats)
            {
                int length = repeat & 15;
                int copies = (repeat >> 4) + 1;
                counts[length] += copies;
                for (int i = 0; i < copies; i++) lengths.Add(length);
            }
            symbols = Enumerable.Range(0, lengths.Count).Where(i => lengths[i] > 0).OrderBy(i => lengths[i]).ToArray();
        }

        public int Decode(ref BitReader bits)
        {
            int code = 0, first = 0, offset = 0;
            for (int length = 1; length <= MaxBits; length++)
            {
                code = (code << 1) | (bits.Read(1) ^ 1);
                int count = counts[length];
                if (code >= first && code < first + count) return symbols[offset + code - first];
                offset += count;
                first = (first + count) << 1;
            }
            throw new InvalidDataException("Invalid PKWARE Huffman code.");
        }
    }
}
