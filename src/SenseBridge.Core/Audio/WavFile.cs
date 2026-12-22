using System.Buffers.Binary;

namespace SenseBridge.Audio;

/// <summary>A sound read from a file: interleaved samples (−1…1), channels, rate.</summary>
public sealed record WavSound(float[] Samples, int Channels, int SampleRate)
{
    public double Seconds => Samples.Length / (double)Channels / SampleRate;
}

/// <summary>A WAV file that cannot be played: not WAV, a format we do not read, or too long.</summary>
public sealed class WavFormatException(string code, string message) : Exception(message)
{
    /// <summary><c>format</c> (not WAV or an unsupported encoding) or <c>long</c> (over <see cref="WavFile.MaxSeconds"/>).</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Reads WAV files for haptics (SPEC §10.4): PCM 8, 16, 24 and 32-bit and 32-bit float, including the extensible
/// header, any channel count and rate, up to <see cref="MaxSeconds"/>.
/// </summary>
public static class WavFile
{
    public const int MaxSeconds = 120;
    private const ushort Pcm = 1, Float = 3, Extensible = 0xFFFE;

    public static WavSound Read(string path) => Read(File.ReadAllBytes(path));

    public static WavSound Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file[..4].SequenceEqual("RIFF"u8) || !file[8..12].SequenceEqual("WAVE"u8))
            throw new WavFormatException("format", "Not a WAV file.");
        ushort tag = 0, channels = 0, bits = 0;
        var rate = 0;
        ReadOnlySpan<byte> data = default;
        var at = 12;
        while (at + 8 <= file.Length)
        {
            var id = file.Slice(at, 4);
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 4)..]), (uint)(file.Length - at - 8));
            var body = file.Slice(at + 8, size);
            if (id.SequenceEqual("fmt "u8) && body.Length >= 16)
            {
                tag = BinaryPrimitives.ReadUInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
                // WAVE_FORMAT_EXTENSIBLE: the real encoding is the first two bytes of the sub-format GUID.
                if (tag == Extensible && body.Length >= 26) tag = BinaryPrimitives.ReadUInt16LittleEndian(body[24..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                data = body;
            }
            at += 8 + size + (size & 1);
        }
        var supported = tag == Pcm && bits is 8 or 16 or 24 or 32 || tag == Float && bits == 32;
        if (!supported || channels == 0 || rate is < 1000 or > 384_000)
            throw new WavFormatException("format", "Only PCM (8–32-bit) and 32-bit float WAV files can be played.");
        var bytes = bits / 8;
        var frames = data.Length / (bytes * channels);
        if (frames > (long)MaxSeconds * rate) throw new WavFormatException("long", $"Files up to {MaxSeconds / 60} minutes can be played.");
        var samples = new float[frames * channels];
        for (var i = 0; i < samples.Length; i++)
        {
            var s = data.Slice(i * bytes, bytes);
            samples[i] = tag == Float ? BinaryPrimitives.ReadSingleLittleEndian(s) : bits switch
            {
                8 => (s[0] - 128) / 128f,
                16 => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                24 => ((s[2] << 24 | s[1] << 16 | s[0] << 8) >> 8) / 8388608f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
            };
        }
        return new WavSound(samples, channels, rate);
    }
}
