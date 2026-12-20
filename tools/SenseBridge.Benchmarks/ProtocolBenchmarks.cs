using BenchmarkDotNet.Attributes;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Triggers;

namespace SenseBridge.Benchmarks;

/// <summary>Hot-path costs: parsing an input report, building an output report, CRC, trigger packing (SPEC §7.3).</summary>
[MemoryDiagnoser]
public class ProtocolBenchmarks
{
    private readonly byte[] _btInput = Convert.FromHexString(
        "3101807f00ff10f02a2882050000000000640038ff2c010000002000e040e201000003e8431f80000000000000000000000000000000" +
        "1701000000000000000000000000000000000000de33a957");

    private readonly DualSenseProtocol _bt = new(ControllerKind.DualSense, Transport.Bluetooth);
    private readonly DualSenseProtocol _usb = new(ControllerKind.DualSense, Transport.Usb);
    private readonly byte[] _btOutput = new byte[78];
    private readonly byte[] _usbOutput = new byte[63];
    private readonly OutputState _output = OutputState.Default;
    private ControllerState _state;
    private TriggerEffect _effect;

    [Benchmark]
    public bool ParseBluetoothInput() => _bt.TryParseInput(_btInput, ref _state);

    [Benchmark]
    public void BuildBluetoothOutput() => _bt.BuildOutput(_output, _btOutput);

    [Benchmark]
    public void BuildUsbOutput() => _usb.BuildOutput(_output, _usbOutput);

    [Benchmark]
    public uint Crc32Of78Bytes() => Crc32.Compute(Crc32.InputSeed, _btInput.AsSpan(0, 74));

    [Benchmark]
    public bool PackSlopeFeedback() => TriggerEffects.SlopeFeedback(ref _effect, 0, 9, 1, 8);
}
