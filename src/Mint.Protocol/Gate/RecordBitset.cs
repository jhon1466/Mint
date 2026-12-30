namespace Mint.Protocol.Gate;

/// <summary>
/// Bitset tables of 0x671 (<c>quest</c>, <c>BigWorld</c>): rows <c>[int32 chunk, raw8 bits]</c>, where bit
/// <c>n</c> lives in chunk <c>n / 64</c>, bit <c>n % 64</c> (least significant first). Only non-empty chunks are sent.
/// </summary>
public static class RecordBitset
{
    public static List<RecordValue[]> ToRows(IEnumerable<int> bits)
    {
        var chunks = new SortedDictionary<int, ulong>();
        foreach (int bit in bits)
        {
            if (bit < 0) throw new ArgumentOutOfRangeException(nameof(bits), bit, "bit index must be >= 0");
            chunks.TryGetValue(bit / 64, out var v);
            chunks[bit / 64] = v | (1UL << (bit % 64));
        }
        return chunks.Select(c => new RecordValue[] { c.Key, new(RecordType.Raw8, unchecked((long)c.Value)) }).ToList();
    }

    public static IEnumerable<int> FromRows(IEnumerable<(int Chunk, ulong Bits)> rows)
    {
        foreach (var (chunk, bits) in rows)
            for (int i = 0; i < 64; i++)
                if ((bits & (1UL << i)) != 0) yield return chunk * 64 + i;
    }
}
