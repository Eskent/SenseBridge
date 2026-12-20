using SenseBridge.Protocol;

namespace SenseBridge.Tests;

public class Crc32Tests
{
    [Fact]
    public void StandardCheckValue()
    {
        // CRC-32/ISO-HDLC check value for "123456789".
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
    }

    [Fact]
    public void OutputSeedMatchesSAxenseConstant()
    {
        // SAxense starts its running CRC at ~0xEADA2D49, i.e. CRC-32 of the single byte 0xA2. PROTOCOL.md §2.
        Assert.Equal(0xEADA2D49u, Crc32.Compute([Crc32.OutputSeed]));
    }

    [Theory]
    [InlineData(Crc32.InputSeed)]
    [InlineData(Crc32.OutputSeed)]
    [InlineData(Crc32.FeatureSeed)]
    public void SeededEqualsPrefixed(byte seed)
    {
        var data = new byte[] { 0x31, 0x10, 0x20, 0xFF, 0x00, 0x7A };
        var prefixed = new byte[data.Length + 1];
        prefixed[0] = seed;
        data.CopyTo(prefixed, 1);
        Assert.Equal(Crc32.Compute(prefixed), Crc32.Compute(seed, data));
    }

    [Fact]
    public void AppendThenVerify()
    {
        var report = new byte[78];
        report[0] = 0x31;
        report[5] = 0x42;
        Crc32.Append(Crc32.OutputSeed, report);
        Assert.True(Crc32.Verify(Crc32.OutputSeed, report));
        report[5] ^= 1;
        Assert.False(Crc32.Verify(Crc32.OutputSeed, report));
    }
}
