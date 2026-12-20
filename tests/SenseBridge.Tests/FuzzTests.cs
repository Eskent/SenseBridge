using SenseBridge.Diagnostics;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Protocol.DualShock4;

namespace SenseBridge.Tests;

/// <summary>
/// Random, truncated and bit-flipped input must never throw (SPEC §4.4). Fixed seeds keep failures reproducible.
/// </summary>
public class FuzzTests
{
    private const int Iterations = 200_000;

    private static IEnumerable<IControllerProtocol> AllProtocols() =>
    [
        new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb),
        new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth),
        new DualSenseProtocol(ControllerKind.DualSenseEdge, Transport.Usb),
        new DualShock4Protocol(Transport.Usb),
        new DualShock4Protocol(Transport.Bluetooth),
    ];

    [Fact]
    public void RandomReportsNeverThrow()
    {
        var rng = new Random(20261219);
        var buffer = new byte[160];
        foreach (var protocol in AllProtocols())
        {
            var state = new ControllerState();
            for (var i = 0; i < Iterations; i++)
            {
                var len = rng.Next(0, buffer.Length + 1);
                rng.NextBytes(buffer.AsSpan(0, len));
                // Bias the first byte towards real report IDs so deeper code paths run.
                if (len > 0 && rng.Next(2) == 0) buffer[0] = (byte)(rng.Next(3) switch { 0 => 0x01, 1 => 0x31, _ => 0x11 });
                _ = protocol.TryParseInput(buffer.AsSpan(0, len), ref state);
            }
        }
    }

    [Fact]
    public void TruncatedAndBitFlippedRealReportsNeverThrow()
    {
        using var w = new StringWriter();
        DemoSession.Write(w, seconds: 1);
        var seeds = SessionLog.Parse(w.ToString().Split('\n')).Inputs.Select(r => r.Data).ToList();
        var bt = Convert.FromHexString(
            "3101807f00ff10f02a2882050000000000640038ff2c010000002000e040e201000003e8431f80000000000000000000000000000000" +
            "1701000000000000000000000000000000000000de33a957");
        seeds.Add(bt);

        var rng = new Random(42);
        foreach (var protocol in AllProtocols())
        {
            var state = new ControllerState();
            for (var i = 0; i < Iterations / 4; i++)
            {
                var seed = seeds[rng.Next(seeds.Count)];
                var data = seed.AsSpan(0, rng.Next(0, seed.Length + 1)).ToArray();
                if (data.Length > 0)
                {
                    for (var f = rng.Next(0, 4); f > 0; f--) data[rng.Next(data.Length)] ^= (byte)(1 << rng.Next(8));
                }
                _ = protocol.TryParseInput(data, ref state);
            }
        }
    }

    [Fact]
    public void FeatureParsersNeverThrowOnShortOrRandomData()
    {
        var rng = new Random(7);
        var buffer = new byte[80];
        for (var i = 0; i < Iterations / 10; i++)
        {
            var len = rng.Next(0, buffer.Length + 1);
            rng.NextBytes(buffer.AsSpan(0, len));
            if (len > 0) buffer[0] = 0x05;
            _ = DualSenseProtocol.TryParseCalibration(buffer.AsSpan(0, len), out _);
            if (len >= 0x2E) DualSenseProtocol.ParseFirmware(buffer.AsSpan(0, len), out _, out _, out _);
        }
    }

    [Fact]
    public void SessionLogParserNeverThrows()
    {
        var rng = new Random(99);
        const string alphabet = "+-0123456789ABCDEFabcdefxyz INOUT#=.\t";
        var lines = new string[2000];
        for (var i = 0; i < lines.Length; i++)
        {
            var chars = new char[rng.Next(0, 80)];
            for (var c = 0; c < chars.Length; c++) chars[c] = alphabet[rng.Next(alphabet.Length)];
            lines[i] = new string(chars);
        }
        _ = SessionLog.Parse(lines, "fuzz-DualShock4-Bluetooth.txt");
    }

    [Fact]
    public void OutputBuildersAcceptAnyState()
    {
        var rng = new Random(3);
        foreach (var protocol in AllProtocols())
        {
            var report = new byte[protocol.OutputReportSize];
            for (var i = 0; i < 10_000; i++)
            {
                var o = new OutputState
                {
                    RumbleLeft = (byte)rng.Next(256),
                    RumbleRight = (byte)rng.Next(256),
                    LightbarR = (byte)rng.Next(256),
                    PlayerLeds = (byte)rng.Next(256),
                    MuteLed = (MuteLed)rng.Next(256),
                };
                rng.NextBytes(o.LeftTrigger);
                rng.NextBytes(o.RightTrigger);
                protocol.BuildOutput(o, report);
                if (protocol.Transport == Transport.Bluetooth) Assert.True(Crc32.Verify(Crc32.OutputSeed, report));
            }
        }
    }
}
