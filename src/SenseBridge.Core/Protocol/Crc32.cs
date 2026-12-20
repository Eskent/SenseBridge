namespace SenseBridge.Protocol;

/// <summary>
/// CRC-32 (IEEE, reflected) with the one-byte seed prefix used by Sony Bluetooth reports.
/// PROTOCOL.md §2.
/// </summary>
public static class Crc32
{
    public const byte InputSeed = 0xA1;
    public const byte OutputSeed = 0xA2;
    public const byte FeatureSeed = 0xA3;

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    /// <summary>Plain CRC-32 of <paramref name="data"/>.</summary>
    public static uint Compute(ReadOnlySpan<byte> data) => ~Update(0xFFFFFFFFu, data);

    /// <summary>CRC-32 of <c>seed || data</c>.</summary>
    public static uint Compute(byte seed, ReadOnlySpan<byte> data)
    {
        var crc = Table[(0xFFFFFFFFu ^ seed) & 0xFF] ^ (0xFFFFFFFFu >> 8);
        return ~Update(crc, data);
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Table;
        foreach (var b in data)
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Writes the seeded CRC of report[0..len-4) into the last 4 bytes (little-endian).</summary>
    public static void Append(byte seed, Span<byte> report)
    {
        var crc = Compute(seed, report[..^4]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(report[^4..], crc);
    }

    /// <summary>Checks the seeded CRC stored in the last 4 bytes.</summary>
    public static bool Verify(byte seed, ReadOnlySpan<byte> report)
    {
        if (report.Length < 5) return false;
        var stored = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(report[^4..]);
        return stored == Compute(seed, report[..^4]);
    }
}
