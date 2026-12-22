// DualSense USB descriptors (audio functions and HID) ported from DSZ
// (github.com/MaximumFreak/dsz, crates/dsz/src/virt/usbip/descriptors.rs and mod.rs), rewritten for SenseBridge.
// The HID report descriptor is the controller's own, as dumped in dogtopus's public write-up
// (gist.github.com/dogtopus/894da226d73afb3bdd195df41b3a26aa).
//
// MIT License — Copyright (c) 2026 DSZ contributors
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of
// the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
// THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.

using System.Buffers.Binary;
using System.Diagnostics;

namespace SenseBridge.Virtual.UsbIp;

/// <summary>
/// A wired DualSense (054C:0CE6) as games know it (SPEC §10.3): high speed, interface 0 audio control, 1 render
/// streaming (4 channels, 48 kHz, 16-bit, ISO OUT 0x01: speaker in 1–2, haptic actuators in 3–4), 2 capture streaming
/// (stereo microphone, ISO IN 0x82), 3 HID (interrupt IN 0x84, OUT 0x03). Windows binds its own USB audio and HID
/// drivers, so a game that supports the DualSense finds one, with its sound device.
/// <para>
/// Phase 5 prototype: input and output reports go both ways; the game's audio is received and measured
/// (<see cref="Audio"/>), and can be tapped (<see cref="RenderTap"/>). Feature reports come from the real controller.
/// </para>
/// </summary>
public sealed class DualSenseDevice : VirtualUsbDevice
{
    public const int RenderChannels = 4;
    public const int SampleRate = 48_000;

    /// <summary>Stereo 16-bit microphone frames in one 1 ms packet.</summary>
    private const int CapturePacket = 48 * 2 * 2;

    private const byte IfAudioControl = 0, IfRender = 1, IfCapture = 2, IfHid = 3;
    private const uint EpRender = 1, EpCapture = 2;
    private const byte UnitSpeaker = 2, UnitMic = 5;
    private static readonly (short Min, short Max, short Res) SpeakerVolume = (unchecked((short)0xC400), 0, 0x0100);
    private static readonly (short Min, short Max, short Res) MicVolume = (0, 48 * 256, 0x7A);

    private static readonly byte[] DeviceDescriptor =
    [
        0x12, 0x01, 0x00, 0x02, // USB 2.0
        0x00, 0x00, 0x00, 0x40, // class per interface, EP0 64 bytes
        0x4C, 0x05, 0xE6, 0x0C, // 054C:0CE6
        0x00, 0x01,             // bcdDevice 1.00
        0x01, 0x02, 0x03, 0x01, // strings: manufacturer, product, serial; one configuration
    ];

    /// <summary>The controller's report descriptor (273 bytes): input 1, output 2, and the feature reports.</summary>
    private static readonly byte[] ReportDescriptor =
    [
        0x05, 0x01, 0x09, 0x05, 0xA1, 0x01, 0x85, 0x01, 0x09, 0x30, 0x09, 0x31, 0x09, 0x32, 0x09, 0x35,
        0x09, 0x33, 0x09, 0x34, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x06, 0x81, 0x02, 0x06,
        0x00, 0xFF, 0x09, 0x20, 0x95, 0x01, 0x81, 0x02, 0x05, 0x01, 0x09, 0x39, 0x15, 0x00, 0x25, 0x07,
        0x35, 0x00, 0x46, 0x3B, 0x01, 0x65, 0x14, 0x75, 0x04, 0x95, 0x01, 0x81, 0x42, 0x65, 0x00, 0x05,
        0x09, 0x19, 0x01, 0x29, 0x0F, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x0F, 0x81, 0x02, 0x06,
        0x00, 0xFF, 0x09, 0x21, 0x95, 0x0D, 0x81, 0x02, 0x06, 0x00, 0xFF, 0x09, 0x22, 0x15, 0x00, 0x26,
        0xFF, 0x00, 0x75, 0x08, 0x95, 0x34, 0x81, 0x02, 0x85, 0x02, 0x09, 0x23, 0x95, 0x2F, 0x91, 0x02,
        0x85, 0x05, 0x09, 0x33, 0x95, 0x28, 0xB1, 0x02, 0x85, 0x08, 0x09, 0x34, 0x95, 0x2F, 0xB1, 0x02,
        0x85, 0x09, 0x09, 0x24, 0x95, 0x13, 0xB1, 0x02, 0x85, 0x0A, 0x09, 0x25, 0x95, 0x1A, 0xB1, 0x02,
        0x85, 0x20, 0x09, 0x26, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0x21, 0x09, 0x27, 0x95, 0x04, 0xB1, 0x02,
        0x85, 0x22, 0x09, 0x40, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0x80, 0x09, 0x28, 0x95, 0x3F, 0xB1, 0x02,
        0x85, 0x81, 0x09, 0x29, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0x82, 0x09, 0x2A, 0x95, 0x09, 0xB1, 0x02,
        0x85, 0x83, 0x09, 0x2B, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0x84, 0x09, 0x2C, 0x95, 0x3F, 0xB1, 0x02,
        0x85, 0x85, 0x09, 0x2D, 0x95, 0x02, 0xB1, 0x02, 0x85, 0xA0, 0x09, 0x2E, 0x95, 0x01, 0xB1, 0x02,
        0x85, 0xE0, 0x09, 0x2F, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0xF0, 0x09, 0x30, 0x95, 0x3F, 0xB1, 0x02,
        0x85, 0xF1, 0x09, 0x31, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0xF2, 0x09, 0x32, 0x95, 0x0F, 0xB1, 0x02,
        0x85, 0xF4, 0x09, 0x35, 0x95, 0x3F, 0xB1, 0x02, 0x85, 0xF5, 0x09, 0x36, 0x95, 0x03, 0xB1, 0x02,
        0xC0,
    ];

    private static readonly byte[] HidDescriptor =
        [0x09, 0x21, 0x11, 0x01, 0x00, 0x01, 0x22, (byte)ReportDescriptor.Length, (byte)(ReportDescriptor.Length >> 8)];

    private static readonly byte[] ConfigurationDescriptor = BuildConfiguration();

    private readonly Func<byte, byte[]?> _readFeature;
    private readonly byte[] _serial;
    private readonly Lock _gate = new();
    private readonly byte[] _latest = new byte[DualSenseReport.InputLength];
    private readonly byte[] _alt = new byte[4];
    private byte _idle;
    private bool _speakerMute, _micMute;
    private short _speakerVolume, _micVolume = MicVolume.Max;

    /// <param name="number">1–8, makes the serial unique per virtual pad.</param>
    /// <param name="readFeature">Reads a feature report (id first) from the real controller; null when it fails.</param>
    public DualSenseDevice(int number, Func<byte, byte[]?> readFeature)
    {
        _readFeature = readFeature;
        _serial = StringDescriptor(VirtualIds.DualSenseSerial(number));
        _latest[0] = 0x01;
    }

    public override string Name => "DualSense";
    public override ushort VendorId => 0x054C;
    public override ushort ProductId => 0x0CE6;
    public override ushort Release => 0x0100;
    public override uint Speed => UsbIpWire.SpeedHigh;
    public override byte InterfaceCount => 4;
    public override uint InputEndpoint => 4;  // 0x84
    public override uint OutputEndpoint => 3; // 0x03
    public override bool HasIsochronous => true;

    /// <summary>The game wrote output report 2 (by interrupt OUT or SET_REPORT). On the connection thread.</summary>
    public event Action<DualSenseGameOutput>? Output;

    /// <summary>Counters of the game's sound, read by diagnostics and the CLI.</summary>
    public VirtualAudioStats Audio { get; } = new();

    /// <summary>The game's sound as it arrives: 4 interleaved 16-bit channels at 48 kHz. On the connection thread.</summary>
    public Action<ReadOnlySpan<byte>>? RenderTap { get; set; }

    /// <summary>The latest input report, for GET_REPORT on endpoint 0. Called on the controller's read thread.</summary>
    public void SetLatest(ReadOnlySpan<byte> report)
    {
        lock (_gate) report.CopyTo(_latest);
    }

    public override byte[]? Control(in SetupPacket setup, ReadOnlySpan<byte> outData)
    {
        var iface = (byte)setup.Index;
        return (setup.Kind, setup.Recipient) switch
        {
            (0, _) => Standard(setup, iface),
            (1, 1) when iface == IfHid => Hid(setup, outData),
            (1, 1) when iface == IfAudioControl => AudioControl(setup, outData),
            // Sampling frequency on an endpoint: fixed at 48 kHz.
            (1, 2) when setup.Request == 0x01 => [],
            (1, 2) when setup.Request is >= 0x81 and <= 0x84 => [0x80, 0xBB, 0x00],
            _ => null,
        };
    }

    public override void InterruptOut(ReadOnlySpan<byte> data)
    {
        if (DualSenseReport.TryParseOutput(data, out var output)) Output?.Invoke(output);
    }

    public override void IsochronousOut(uint endpoint, ReadOnlySpan<byte> data, ReadOnlySpan<int> packetLengths)
    {
        if (endpoint != EpRender) return;
        Audio.Received(data, packetLengths, _speakerMute);
        RenderTap?.Invoke(data);
    }

    /// <summary>The microphone sends silence: real capture arrives with Phase 7.</summary>
    public override void IsochronousIn(uint endpoint, ReadOnlySpan<int> packetLengths, Span<int> actual, Span<byte> data)
    {
        var at = 0;
        for (var i = 0; i < packetLengths.Length; i++)
        {
            var n = endpoint == EpCapture ? Math.Min(packetLengths[i], CapturePacket) : 0;
            data.Slice(at, n).Clear();
            actual[i] = n;
            at += n;
        }
        if (endpoint == EpCapture) Audio.CaptureSent(packetLengths.Length);
    }

    private byte[]? Standard(in SetupPacket setup, byte iface)
    {
        switch (setup.Request)
        {
            case 0x00: return [0, 0];
            case 0x01 or 0x03: return [];
            case 0x06: return Descriptor(setup);
            case 0x08: return [1];
            case 0x09:
                Array.Clear(_alt);
                Audio.StreamOpen = false;
                return [];
            case 0x0A: return iface < _alt.Length ? [_alt[iface]] : null;
            case 0x0B:
                if (iface >= _alt.Length) return null;
                _alt[iface] = (byte)setup.Value;
                if (iface == IfRender)
                {
                    Audio.StreamOpen = setup.Value != 0;
                    Serilog.Log.Information("Virtual DualSense: game audio {State}", setup.Value != 0 ? "opened" : "closed");
                }
                return [];
            default: return null;
        }
    }

    private byte[]? Descriptor(in SetupPacket setup) => (setup.DescriptorType, setup.DescriptorIndex) switch
    {
        (1, _) => DeviceDescriptor,
        (2, _) => ConfigurationDescriptor,
        (3, 0) => Languages,
        (3, 1) => StringDescriptor("Sony Interactive Entertainment"),
        (3, 2) => StringDescriptor("Wireless Controller"),
        (3, 3) => _serial,
        (0x21, _) when setup.Recipient == 1 => HidDescriptor,
        (0x22, _) when setup.Recipient == 1 => ReportDescriptor,
        _ => null,
    };

    /// <summary>
    /// The feature reports games and Steam read: calibration 0x05, pairing 0x09, firmware 0x20 (PROTOCOL.md §6). No
    /// other id is ever asked of the real controller.
    /// </summary>
    private static bool ReadableFeature(byte id) => id is 0x05 or 0x09 or 0x20;

    /// <summary>HID class requests (HID 1.11 §7.2). Features are the real controller's; nothing is ever written to it.</summary>
    private byte[]? Hid(in SetupPacket setup, ReadOnlySpan<byte> outData)
    {
        var type = setup.Value >> 8;
        var id = (byte)setup.Value;
        switch (setup.Request)
        {
            case 0x01 when type == 1:
                lock (_gate) return [.. _latest];
            case 0x01 when type == 3:
                return ReadableFeature(id) ? _readFeature(id) : null;
            case 0x09 when type == 2:
                InterruptOut(outData);
                return [];
            case 0x09 when type == 3:
                // A feature write (test commands, firmware): acknowledged, never passed to the real controller.
                return [];
            case 0x02: return [_idle];
            case 0x0A:
                _idle = (byte)(setup.Value >> 8);
                return [];
            case 0x03: return [1];
            case 0x0B: return [];
            default: return null;
        }
    }

    /// <summary>Feature units of the audio function: mute and volume of the speaker (2) and the microphone (5).</summary>
    private byte[]? AudioControl(in SetupPacket setup, ReadOnlySpan<byte> data)
    {
        var unit = (byte)(setup.Index >> 8);
        var selector = (byte)(setup.Value >> 8);
        if (unit is not (UnitSpeaker or UnitMic)) return null;
        var speaker = unit == UnitSpeaker;
        var (min, max, res) = speaker ? SpeakerVolume : MicVolume;
        switch (selector, setup.Request)
        {
            case (1, 0x01):
                var mute = data.Length > 0 && data[0] != 0;
                if (speaker) _speakerMute = mute;
                else _micMute = mute;
                return [];
            case (1, 0x81):
                return [(byte)((speaker ? _speakerMute : _micMute) ? 1 : 0)];
            case (2, 0x01):
                var v = data.Length >= 2 ? Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(data), min, max) : max;
                if (speaker) _speakerVolume = v;
                else _micVolume = v;
                return [];
            case (2, 0x81): return Le(speaker ? _speakerVolume : _micVolume);
            case (2, 0x82): return Le(min);
            case (2, 0x83): return Le(max);
            case (2, 0x84): return Le(res);
            default: return null;
        }

        static byte[] Le(short v) => [(byte)v, (byte)(v >> 8)];
    }

    private static byte[] BuildConfiguration()
    {
        var c = new List<byte> { 0x09, 0x02, 0x00, 0x00, 0x04, 0x01, 0x00, 0xC0, 0xFA }; // 4 interfaces, self-powered, 500 mA
        // Interface 0: audio control, with the topology of both streams.
        c.AddRange([0x09, 0x04, 0x00, 0x00, 0x00, 0x01, 0x01, 0x00, 0x00]);
        c.AddRange([0x0A, 0x24, 0x01, 0x00, 0x01, 0x49, 0x00, 0x02, 0x01, 0x02]);                   // header: streaming 1 and 2
        c.AddRange([0x0C, 0x24, 0x02, 0x01, 0x01, 0x01, 0x06, 0x04, 0x33, 0x00, 0x00, 0x00]);       // IT 1: USB stream, 4 ch
        c.AddRange([0x0C, 0x24, 0x06, 0x02, 0x01, 0x01, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00]);       // FU 2: mute, volume
        c.AddRange([0x09, 0x24, 0x03, 0x03, 0x01, 0x03, 0x04, 0x02, 0x00]);                         // OT 3: speaker
        c.AddRange([0x0C, 0x24, 0x02, 0x04, 0x02, 0x04, 0x03, 0x02, 0x03, 0x00, 0x00, 0x00]);       // IT 4: headset mic, 2 ch
        c.AddRange([0x09, 0x24, 0x06, 0x05, 0x04, 0x01, 0x03, 0x00, 0x00]);                         // FU 5
        c.AddRange([0x09, 0x24, 0x03, 0x06, 0x01, 0x01, 0x01, 0x05, 0x00]);                         // OT 6: USB stream
        // Interface 1: render; alt 0 idle, alt 1 streaming 4 ch 16-bit 48 kHz, ISO OUT 0x01 adaptive, 392 bytes, 1 ms.
        c.AddRange([0x09, 0x04, 0x01, 0x00, 0x00, 0x01, 0x02, 0x00, 0x00]);
        c.AddRange([0x09, 0x04, 0x01, 0x01, 0x01, 0x01, 0x02, 0x00, 0x00]);
        c.AddRange([0x07, 0x24, 0x01, 0x01, 0x01, 0x01, 0x00]);
        c.AddRange([0x0B, 0x24, 0x02, 0x01, 0x04, 0x02, 0x10, 0x01, 0x80, 0xBB, 0x00]);
        c.AddRange([0x09, 0x05, 0x01, 0x09, 0x88, 0x01, 0x04, 0x00, 0x00]);
        c.AddRange([0x07, 0x25, 0x01, 0x00, 0x00, 0x00, 0x00]);
        // Interface 2: capture; stereo 16-bit 48 kHz, ISO IN 0x82 async, 196 bytes, 1 ms.
        c.AddRange([0x09, 0x04, 0x02, 0x00, 0x00, 0x01, 0x02, 0x00, 0x00]);
        c.AddRange([0x09, 0x04, 0x02, 0x01, 0x01, 0x01, 0x02, 0x00, 0x00]);
        c.AddRange([0x07, 0x24, 0x01, 0x06, 0x01, 0x01, 0x00]);
        c.AddRange([0x0B, 0x24, 0x02, 0x01, 0x02, 0x02, 0x10, 0x01, 0x80, 0xBB, 0x00]);
        c.AddRange([0x09, 0x05, 0x82, 0x05, 0xC4, 0x00, 0x04, 0x00, 0x00]);
        c.AddRange([0x07, 0x25, 0x01, 0x00, 0x00, 0x00, 0x00]);
        // Interface 3: HID; interrupt IN 0x84 and OUT 0x03, 64 bytes, every 1 ms (bInterval 4 at high speed).
        c.AddRange([0x09, 0x04, 0x03, 0x00, 0x02, 0x03, 0x00, 0x00, 0x00]);
        c.AddRange(HidDescriptor);
        c.AddRange([0x07, 0x05, 0x84, 0x03, 0x40, 0x00, 0x04]);
        c.AddRange([0x07, 0x05, 0x03, 0x03, 0x40, 0x00, 0x04]);
        c[2] = (byte)c.Count;
        c[3] = (byte)(c.Count >> 8);
        return [.. c];
    }

    internal static int ConfigurationLength => ConfigurationDescriptor.Length;
}

/// <summary>
/// The virtual DualSense's audio, measured (the Phase 5 question: does USB audio survive USB/IP?): packets and bytes,
/// gaps between arrivals, the loudest sample per channel. Thread-safe counters; <see cref="Take"/> reads and resets
/// the per-interval values.
/// </summary>
public sealed class VirtualAudioStats
{
    private readonly Lock _lock = new();
    private long _packets, _bytes, _urbs, _capturePackets, _lastArrival;
    private double _maxGapMs;
    private readonly int[] _peak = new int[DualSenseDevice.RenderChannels];
    private long _intervalPackets;
    private long _lastClickFrame = long.MinValue / 2, _frames;
    private readonly Queue<double> _clicks = new();

    /// <summary>The game opened the render stream (interface 1, alternate setting 1).</summary>
    public volatile bool StreamOpen;

    public readonly record struct Snapshot(long Packets, long Bytes, long Urbs, long CapturePackets, long IntervalPackets, double MaxGapMs,
        int Peak1, int Peak2, int Peak3, int Peak4);

    internal void Received(ReadOnlySpan<byte> data, ReadOnlySpan<int> packetLengths, bool muted)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (_lastArrival != 0)
            {
                var gap = (now - _lastArrival) * 1000.0 / Stopwatch.Frequency;
                if (gap > _maxGapMs) _maxGapMs = gap;
            }
            _lastArrival = now;
            _urbs++;
            _packets += packetLengths.Length;
            _intervalPackets += packetLengths.Length;
            _bytes += data.Length;
            if (muted) return;
            // Peak per channel: 4 interleaved 16-bit samples per frame.
            for (var i = 0; i + 8 <= data.Length; i += 8, _frames++)
            {
                for (var ch = 0; ch < 4; ch++)
                {
                    var v = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(data[(i + ch * 2)..]));
                    if (v > _peak[ch]) _peak[ch] = v;
                    // A click: a full-scale sample in channel 3 at least 100 ms after the previous one (TestGame
                    // writes one every 500 ms), stamped with this packet's arrival, for latency measurements.
                    if (ch == 2 && v > 30_000 && _frames - _lastClickFrame > 4_800)
                    {
                        _lastClickFrame = _frames;
                        if (_clicks.Count < 64) _clicks.Enqueue(now * 1000.0 / Stopwatch.Frequency);
                    }
                }
            }
        }
    }

    internal void CaptureSent(int packets) => Interlocked.Add(ref _capturePackets, packets);

    /// <summary>Arrival times of clicks in channel 3 since the last call, in system milliseconds (Stopwatch).</summary>
    public IReadOnlyList<double> TakeClicks()
    {
        lock (_lock)
        {
            var clicks = _clicks.ToArray();
            _clicks.Clear();
            return clicks;
        }
    }

    /// <summary>Totals, and the gap, peaks and packets since the previous call.</summary>
    public Snapshot Take()
    {
        lock (_lock)
        {
            var s = new Snapshot(_packets, _bytes, _urbs, Interlocked.Read(ref _capturePackets), _intervalPackets, _maxGapMs,
                _peak[0], _peak[1], _peak[2], _peak[3]);
            _maxGapMs = 0;
            _intervalPackets = 0;
            Array.Clear(_peak);
            return s;
        }
    }
}
