using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SenseBridge.Mapping;
using SenseBridge.Protocol;
using SenseBridge.Virtual;
using SenseBridge.Virtual.UsbIp;

namespace SenseBridge.Tests;

/// <summary>Phase 4: the virtual Xbox 360 controller — reports, default layout and the USB/IP server (with a fake driver).</summary>
public sealed class VirtualDeviceTests
{
    [Fact]
    public void XusbInputReportLayout()
    {
        var s = new XusbState { Buttons = XusbButtons.A | XusbButtons.Guide, RightTrigger = 200, LeftX = -32768, RightY = 1234 };
        var b = new byte[XusbReport.InputLength];
        XusbReport.WriteInput(s, b);
        Assert.Equal(new byte[] { 0x00, 0x14, 0x00, 0x14, 0, 200 }, b[..6]);
        Assert.Equal(-32768, BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(6)));
        Assert.Equal(1234, BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(12)));
        Assert.All(b[14..], v => Assert.Equal(0, v));
    }

    [Fact]
    public void XusbOutputCommands()
    {
        Assert.True(XusbReport.TryParseRumble([0, 8, 0, 0xC0, 0x40, 0, 0, 0], out var large, out var small));
        Assert.Equal((0xC0, 0x40), (large, small));
        Assert.False(XusbReport.TryParseRumble([1, 3, 7], out _, out _));
        Assert.True(XusbReport.TryParseLed([1, 3, 7], out var led));
        Assert.Equal(1, XusbReport.PlayerFromLed(led));
        Assert.Equal(0, XusbReport.PlayerFromLed(2));
        Assert.Equal(-1, XusbReport.PlayerFromLed(1));
    }

    [Fact]
    public void DefaultMappingFollowsXboxPositions()
    {
        var state = new ControllerState
        {
            Buttons = Buttons.Cross | Buttons.Triangle | Buttons.Create | Buttons.Options | Buttons.PS | Buttons.DpadLeft |
                      Buttons.Touchpad,
            LeftX = 128,
            LeftY = 128,
            RightX = 255,
            RightY = 0,
            L2 = 10,
            R2 = 250,
        };
        var pad = new XusbState();
        DefaultMapping.ToXusb(state, ref pad);
        Assert.Equal(XusbButtons.A | XusbButtons.Y | XusbButtons.Back | XusbButtons.Start | XusbButtons.Guide | XusbButtons.DpadLeft,
            pad.Buttons);
        Assert.Equal((0, 0), ((int)pad.LeftX, (int)pad.LeftY)); // centred exactly
        Assert.True(pad.RightX > 32700);
        Assert.Equal(short.MaxValue, pad.RightY); // stick up is positive in XInput
        Assert.Equal((10, 250), (pad.LeftTrigger, pad.RightTrigger));
    }

    [Fact]
    public void AxesCoverTheFullRange()
    {
        Assert.Equal(short.MinValue, DefaultMapping.Axis(0));
        Assert.Equal(0, DefaultMapping.Axis(128));
        Assert.True(DefaultMapping.Axis(255) > 32700);
        Assert.Equal(short.MaxValue, DefaultMapping.AxisUp(0));
        Assert.Equal(0, DefaultMapping.AxisUp(128));
        Assert.True(DefaultMapping.AxisUp(255) < -32700);
    }

    [Fact]
    public void DeviceRecordIs312Bytes()
    {
        var b = new byte[UsbIpWire.DeviceRecordSize];
        UsbIpWire.WriteDeviceRecord(b, "1-3", 3, UsbIpWire.SpeedFull, 0x045E, 0x028E, 0x0114, 1);
        Assert.Equal("1-3", UsbIpWire.ReadString(b.AsSpan(256, 32)));
        Assert.Equal(new byte[] { 0x04, 0x5E, 0x02, 0x8E, 0x01, 0x14 }, b[300..306]);
        Assert.Equal(new byte[] { 1, 1, 1 }, b[309..312]);
    }

    [Fact]
    public void PluginRequestLayoutPerRelease()
    {
        Assert.Null(UsbIpWin2.Layout(new Version(0, 9, 7, 8)));     // refused: corrupts kernel memory
        Assert.Null(UsbIpWin2.Layout(new Version(0, 9, 9, 0)));     // unknown: never guessed
        Assert.Null(UsbIpWin2.Layout(new Version(0, 9, 8, 2)));     // not released yet: waits for a check on hardware
        var layout = UsbIpWin2.Layout(new Version(0, 9, 8, 1))!.Value;
        var req = UsbIpWin2.PluginRequest(layout, "1-2", 51234);
        Assert.Equal(1124, req.Length);
        Assert.Equal(1124u, BinaryPrimitives.ReadUInt32LittleEndian(req));
        Assert.Equal("1-2", UsbIpWire.ReadString(req.AsSpan(12, 32)));
        Assert.Equal("51234", UsbIpWire.ReadString(req.AsSpan(44, 32)));
        Assert.Equal("127.0.0.1", UsbIpWire.ReadString(req.AsSpan(76, 1025)));
    }

    // ── The server, driven by a fake usbip-win2 over loopback ─────────────────

    [Fact]
    public void ImportHandshake()
    {
        var device = new Xbox360Device(1);
        using var server = new UsbIpServer(device, "1-1", 1, Driver);
        using (var wrong = new FakeDriver(server.Port))
        {
            Assert.Equal(UsbIpWire.StatusNoDevice, wrong.Import("1-9", out _));
        }
        using var driver = new FakeDriver(server.Port);
        Assert.Equal(UsbIpWire.StatusOk, driver.Import("1-1", out var record));
        Assert.Equal(new byte[] { 0x04, 0x5E, 0x02, 0x8E }, record[300..304]);
        using var second = new FakeDriver(server.Port);
        Assert.Equal(UsbIpWire.StatusBusy, second.Import("1-1", out _)); // answered at once, never left waiting
        Assert.True(server.Connected);
    }

    [Fact]
    public void AnswersDescriptorsAndCapabilities()
    {
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        driver.Import("1-1", out _);

        var (status, data) = driver.Control(1, [0x80, 0x06, 0x00, 0x01, 0x00, 0x00, 0x12, 0x00], 18);
        Assert.Equal(0, status);
        Assert.Equal(18, data.Length);
        Assert.Equal(new byte[] { 0x5E, 0x04, 0x8E, 0x02 }, data[8..12]);

        // The configuration, asked for its first 9 bytes, then whole.
        (_, data) = driver.Control(2, [0x80, 0x06, 0x00, 0x02, 0x00, 0x00, 0x09, 0x00], 9);
        Assert.Equal(9, data.Length);
        var total = data[2] | (data[3] << 8);
        (_, data) = driver.Control(3, [0x80, 0x06, 0x00, 0x02, 0x00, 0x00, (byte)total, 0x00], total);
        Assert.Equal(total, data.Length);
        Assert.Equal(new byte[] { 0xFF, 0x5D, 0x01 }, data[14..17]); // interface class/subclass/protocol

        (_, data) = driver.Control(4, [0xC1, 0x01, 0x00, 0x01, 0x00, 0x00, 0x14, 0x00], 20);
        Assert.Equal(new byte[] { 0x00, 0x14, 0xFF, 0xF7 }, data[..4]);

        (status, _) = driver.Control(5, [0x80, 0x06, 0x00, 0x22, 0x00, 0x00, 0x40, 0x00], 64); // no HID report descriptor
        Assert.Equal(UsbIpWire.EPipe, status);
    }

    [Fact]
    public void InputCompletesWaitingRequests()
    {
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        var report = new byte[XusbReport.InputLength];
        XusbReport.WriteInput(new XusbState(), report);
        server.SubmitInput(report); // the state before the driver arrives
        using var driver = new FakeDriver(server.Port);
        driver.Import("1-1", out _);

        // The first request gets the current state at once.
        driver.SubmitIn(10, endpoint: 1, length: 32);
        var (seq, status, data) = driver.ReadRet();
        Assert.Equal((10u, 0, 20), (seq, status, data.Length));

        // The next one waits for a change.
        driver.SubmitIn(11, endpoint: 1, length: 32);
        XusbReport.WriteInput(new XusbState { Buttons = XusbButtons.B }, report);
        server.SubmitInput(report);
        (seq, _, data) = driver.ReadRet();
        Assert.Equal(11u, seq);
        Assert.Equal(0x20, data[3]); // B

        // Unlinking a waiting request cancels it.
        driver.SubmitIn(12, endpoint: 1, length: 32);
        driver.Unlink(13, victim: 12);
        var (unlinkSeq, unlinkStatus) = driver.ReadRetUnlink();
        Assert.Equal((13u, UsbIpWire.EConnReset), (unlinkSeq, unlinkStatus));
    }

    [Fact]
    public void RumbleFromTheGameReachesTheDevice()
    {
        var device = new Xbox360Device(1);
        (byte, byte)? rumble = null;
        var player = -2;
        device.Rumble += (l, s) => rumble = (l, s);
        device.Player += p => player = p;
        using var server = new UsbIpServer(device, "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        driver.Import("1-1", out _);

        driver.SubmitOut(20, endpoint: 1, [0x00, 0x08, 0x00, 0xC0, 0x40, 0x00, 0x00, 0x00]);
        var done = driver.ReadRet();
        Assert.Equal((20u, 0), (done.Seq, done.Status));
        driver.SubmitOut(21, endpoint: 1, [0x01, 0x03, 0x06]);
        driver.ReadRet();
        Assert.Equal(((byte)0xC0, (byte)0x40), rumble);
        Assert.Equal(0, player);
    }

    [Fact]
    public void DisconnectIsReported()
    {
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        using var gone = new ManualResetEventSlim();
        server.Disconnected += gone.Set;
        using (var driver = new FakeDriver(server.Port)) driver.Import("1-1", out _);
        Assert.True(gone.Wait(5000));
        Assert.False(server.Connected);
    }

    [Fact]
    public void InputPathAllocatesNothing()
    {
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        var state = new ControllerState { Buttons = Buttons.Cross, LeftX = 10, R2 = 99 };
        var pad = new XusbState();
        var report = new byte[XusbReport.InputLength];
        for (var i = 0; i < 100; i++) Step(i); // warm up
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) Step(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Step(int i)
        {
            state.LeftY = (byte)i;
            DefaultMapping.ToXusb(state, ref pad);
            XusbReport.WriteInput(pad, report);
            server.SubmitInput(report);
        }
    }

    // ── Virtual DualSense: audio over isochronous transfers ─────────────────

    [Fact]
    public void DualSenseAudioIsPacedAndMeasured()
    {
        var device = new DualSenseDevice(1, _ => null);
        using var server = new UsbIpServer(device, "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        driver.Import("1-1", out var record);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(296))); // high speed

        // The game opens the render stream (interface 1, alternate setting 1).
        var (status, _) = driver.Control(1, [0x01, 0x0B, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00], 0);
        Assert.Equal(0, status);
        Assert.True(device.Audio.StreamOpen);

        // Ten 1 ms packets of 4-channel PCM: a full-scale sample in channel 3.
        var lengths = Enumerable.Repeat(384, 10).ToArray();
        var pcm = new byte[lengths.Sum()];
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4), short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(8 * 10 + 2), 1000);
        var sent = System.Diagnostics.Stopwatch.GetTimestamp();
        driver.SubmitIso(2, UsbIpWire.DirOut, 1, lengths, pcm);
        driver.SubmitIso(3, UsbIpWire.DirOut, 1, lengths, pcm);
        var first = driver.ReadRetIso();
        var second = driver.ReadRetIso();
        var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(sent).TotalMilliseconds;

        Assert.Equal((2u, 3u), (first.Seq, second.Seq));
        Assert.Equal(lengths, first.Actual);
        Assert.Equal(first.StartFrame + 10, second.StartFrame); // back to back, 1 ms per packet
        Assert.InRange(elapsedMs, 15, 200); // the second waits for the first window: real time, not as fast as possible
        var stats = device.Audio.Take();
        Assert.Equal(20, stats.Packets);
        Assert.Equal(short.MaxValue, stats.Peak3);
        Assert.Equal(1000, stats.Peak2);
        Assert.Single(device.Audio.TakeClicks());
    }

    [Fact]
    public void DualSenseMicrophoneSendsSilencePackets()
    {
        using var server = new UsbIpServer(new DualSenseDevice(1, _ => null), "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        driver.Import("1-1", out _);
        driver.SubmitIso(4, UsbIpWire.DirIn, 2, [196, 196, 196], []);
        var ret = driver.ReadRetIso();
        Assert.Equal([192, 192, 192], ret.Actual);
        Assert.Equal(576, ret.Data.Length);
        Assert.All(ret.Data, b => Assert.Equal(0, b));
    }

    [Fact]
    public void DualSenseAnswersAudioAndHidRequests()
    {
        byte[]? asked = null;
        using var server = new UsbIpServer(new DualSenseDevice(1, id => asked = [id, 0xAB]), "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        driver.Import("1-1", out _);

        var (_, config) = driver.Control(1, [0x80, 0x06, 0x00, 0x02, 0x00, 0x00, 0xFF, 0x00], 255);
        Assert.Equal(227, config.Length); // a real DualSense's configuration is 227 bytes long
        Assert.Equal(4, config[4]);

        var (_, serial) = driver.Control(2, [0x80, 0x06, 0x03, 0x03, 0x09, 0x04, 0xFF, 0x00], 255);
        Assert.Equal("SBV1", System.Text.Encoding.Unicode.GetString(serial.AsSpan(2)));

        // Speaker volume range on feature unit 2 (GET_MIN / GET_MAX).
        var (_, min) = driver.Control(3, [0xA1, 0x82, 0x00, 0x02, 0x00, 0x02, 0x02, 0x00], 2);
        var (_, max) = driver.Control(4, [0xA1, 0x83, 0x00, 0x02, 0x00, 0x02, 0x02, 0x00], 2);
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(min) < BinaryPrimitives.ReadInt16LittleEndian(max));

        // A feature report comes from the real controller.
        var (_, feature) = driver.Control(5, [0xA1, 0x01, 0x09, 0x03, 0x03, 0x00, 0x14, 0x00], 20);
        Assert.Equal(new byte[] { 0x09, 0xAB }, feature);
        Assert.NotNull(asked);

        // Only the ones games read: any other id is never asked of the real controller.
        asked = null;
        var (status, _) = driver.Control(6, [0xA1, 0x01, 0x80, 0x03, 0x03, 0x00, 0x40, 0x00], 64);
        Assert.Equal(UsbIpWire.EPipe, status);
        Assert.Null(asked);
    }

    // ── Hardening: only the driver gets in, a bad frame ends only its own connection ─────

    /// <summary>The tests stand in for usbip-win2, whose socket belongs to the System process.</summary>
    private static int? Driver(IPEndPoint local, IPEndPoint remote) => UsbIpServer.SystemProcessId;

    public static TheoryData<string, int, int[]> BadIsoPackets => new()
    {
        // name, transfer length, (offset, length) pairs
        { "negative length", 576, [0, 192, 192, -1, 384, 192] },
        { "packet past the end", 576, [0, 192, 192, 192, 500, 192] },
        { "offset that overflows", 576, [0, 192, int.MaxValue, 192, 384, 192] },
        { "packets longer than the transfer", 300, [0, 192, 0, 192] },
    };

    [Theory]
    [MemberData(nameof(BadIsoPackets))]
    public void BadIsochronousPacketsCloseOnlyThatConnection(string name, int transfer, int[] packets)
    {
        _ = name;
        using var server = new UsbIpServer(new DualSenseDevice(1, _ => null), "1-1", 1, Driver);
        using (var bad = new FakeDriver(server.Port))
        {
            bad.Import("1-1", out _);
            bad.SubmitIsoRaw(1, UsbIpWire.DirIn, 2, transfer, packets.Length / 2, packets);
            Assert.True(bad.ClosedByServer());
        }
        // The server and its clock keep working for the next connection.
        using var driver = new FakeDriver(server.Port);
        Assert.Equal(UsbIpWire.StatusOk, driver.Import("1-1", out _));
        driver.SubmitIso(2, UsbIpWire.DirIn, 2, [196, 196], []); // the microphone
        Assert.Equal([192, 192], driver.ReadRetIso().Actual);
    }

    [Fact]
    public void TooManyPacketsOrAudioToAPadWithoutAudioCloseTheConnection()
    {
        using (var server = new UsbIpServer(new DualSenseDevice(1, _ => null), "1-1", 1, Driver))
        using (var driver = new FakeDriver(server.Port))
        {
            driver.Import("1-1", out _);
            driver.SubmitIsoRaw(1, UsbIpWire.DirIn, 2, 576, 5000, []);
            Assert.True(driver.ClosedByServer());
        }
        using (var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver))
        using (var driver = new FakeDriver(server.Port))
        {
            driver.Import("1-1", out _);
            driver.SubmitIsoRaw(1, UsbIpWire.DirIn, 1, 192, 1, [0, 192]);
            Assert.True(driver.ClosedByServer());
        }
    }

    /// <summary>A gamepad with sound that decides when the server, in the middle of an attach, goes on to its packet clock.</summary>
    private sealed class SlowPad(Action beforeClock) : VirtualUsbDevice
    {
        public override string Name => "Slow";
        public override ushort VendorId => 1;
        public override ushort ProductId => 1;
        public override ushort Release => 1;
        public override uint Speed => 3;
        public override byte InterfaceCount => 1;
        public override uint InputEndpoint => 4;
        public override uint OutputEndpoint => 3;
        public override byte[]? Control(in SetupPacket setup, ReadOnlySpan<byte> outData) => null;

        public override void InterruptOut(ReadOnlySpan<byte> data)
        {
        }

        public override bool HasIsochronous
        {
            get
            {
                beforeClock();
                return true;
            }
        }
    }

    [Fact]
    public void StoppingWaitsForAnAttachInProgress()
    {
        var attached = false;
        var server = new UsbIpServer(new SlowPad(() =>
        {
            Thread.Sleep(200);
            Volatile.Write(ref attached, true);
        }), "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        Assert.Equal(UsbIpWire.StatusOk, driver.Import("1-1", out _));
        server.Dispose();
        Assert.True(Volatile.Read(ref attached)); // or the clock would start on a server that is already gone
    }

    [Fact]
    public void StoppingWhileTheClockStartsNeverFails()
    {
        // Each round the clock thread is created 5 µs later after the stop began, so some rounds hit the very moment.
        for (var round = 0; round < 300; round++)
        {
            var delay = round * Stopwatch.Frequency / 200_000;
            long stopping = 0;
            var server = new UsbIpServer(new SlowPad(() =>
            {
                long begun;
                while ((begun = Volatile.Read(ref stopping)) == 0 || Stopwatch.GetTimestamp() < begun + delay) Thread.SpinWait(1);
            }), "1-1", 1, Driver);
            using var driver = new FakeDriver(server.Port);
            Assert.Equal(UsbIpWire.StatusOk, driver.Import("1-1", out _));
            Volatile.Write(ref stopping, Stopwatch.GetTimestamp());
            var error = Record.Exception(server.Dispose);
            Assert.True(error is null, $"round {round}: {error}");
        }
    }

    [Fact]
    public void OnlyTheDriverMayConnect()
    {
        int? owner = 1234;
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, (_, _) => owner);
        using (var other = new FakeDriver(server.Port))
        {
            other.TrySend(ImportRequest("1-1"));
            Assert.True(other.ClosedByServer()); // closed without a single byte
            Assert.Equal(0, other.Received);
        }
        owner = null; // the owner cannot be told
        using (var unknown = new FakeDriver(server.Port))
        {
            unknown.TrySend(ImportRequest("1-1"));
            Assert.True(unknown.ClosedByServer());
        }
        Assert.False(server.Connected);
        owner = UsbIpServer.SystemProcessId;
        using var driver = new FakeDriver(server.Port);
        Assert.Equal(UsbIpWire.StatusOk, driver.Import("1-1", out _));
    }

    [Fact]
    public void DeviceListTellsNothing()
    {
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        using var driver = new FakeDriver(server.Port);
        var request = new byte[8];
        UsbIpWire.WriteOpCommon(request, UsbIpWire.OpReqDevList, 0);
        driver.TrySend(request);
        var reply = driver.ReadExactly(12);
        Assert.Equal(UsbIpWire.OpRepDevList, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(8))); // no devices, so no bus id
        Assert.True(driver.ClosedByServer());
    }

    [Fact]
    public void ASilentConnectionNeitherWaitsLongNorHoldsUpTheDriver()
    {
        using var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        using var silent = new FakeDriver(server.Port);
        var clock = Stopwatch.StartNew();
        using (var driver = new FakeDriver(server.Port))
        {
            Assert.Equal(UsbIpWire.StatusOk, driver.Import("1-1", out _));
            Assert.True(clock.ElapsedMilliseconds < 500, $"the import waited {clock.ElapsedMilliseconds} ms");
        }
        Assert.True(silent.ClosedByServer());
        Assert.InRange(clock.ElapsedMilliseconds, 500, 3000); // the whole handshake has about a second
    }

    [Fact]
    public async Task ADriverThatStopsReadingCannotHoldTheInputPath()
    {
        var server = new UsbIpServer(new Xbox360Device(1), "1-1", 1, Driver);
        using var gone = new ManualResetEventSlim();
        server.Disconnected += gone.Set;
        using var driver = new FakeDriver(server.Port, receiveBuffer: 1024);
        driver.Import("1-1", out _);
        var report = new byte[XusbReport.InputLength];
        server.SubmitInput(report);

        // Requests keep coming, their answers are never read.
        var flood = Task.Run(() => driver.FloodInputRequests(endpoint: 1, count: 400_000));
        // The controller's side, on a thread of its own: a regression fails the test instead of hanging the run.
        var input = Task.Run(() =>
        {
            var worst = 0L;
            var clock = Stopwatch.StartNew();
            while (!gone.IsSet && clock.ElapsedMilliseconds < 15_000)
            {
                var call = Stopwatch.StartNew();
                report[2] ^= 1;
                server.SubmitInput(report);
                worst = Math.Max(worst, call.ElapsedMilliseconds);
                Thread.Sleep(1);
            }
            return worst;
        });
        var worst = await input.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(gone.IsSet, "the stalled connection was never closed");
        Assert.True(worst < 1000, $"SubmitInput waited {worst} ms");
        var dispose = Stopwatch.StartNew();
        await Task.Run(server.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispose.ElapsedMilliseconds < 2000, $"Dispose took {dispose.ElapsedMilliseconds} ms");
        await flood.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static byte[] ImportRequest(string busId)
    {
        var req = new byte[8 + 32];
        UsbIpWire.WriteOpCommon(req, UsbIpWire.OpReqImport, 0);
        UsbIpWire.WriteString(req.AsSpan(8, 32), busId);
        return req;
    }

    [Fact]
    public void BusIdsCannotBeGuessed()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => UsbIpServer.NewBusId()).ToHashSet();
        Assert.True(ids.Count > 45);
        Assert.All(ids, id => Assert.Matches(@"^\d+-\d+(\.\d+)+$", id));
        Assert.All(ids, id => Assert.True(id.Length < UsbIpWire.BusIdSize));
    }

    /// <summary>Plays usbip-win2's side of the connection.</summary>
    private sealed class FakeDriver : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly Dictionary<uint, uint> _directions = [];

        public FakeDriver(int port, int receiveBuffer = 0)
        {
            _client = new TcpClient();
            if (receiveBuffer > 0) _client.ReceiveBufferSize = receiveBuffer;
            _client.Connect("127.0.0.1", port);
            _stream = _client.GetStream();
            _stream.ReadTimeout = 5000;
        }

        /// <summary>Bytes read by <see cref="ClosedByServer"/> before the end.</summary>
        public int Received { get; private set; }

        /// <summary>Sends bytes; a server that already closed the connection is no error.</summary>
        public void TrySend(byte[] bytes)
        {
            try
            {
                _stream.Write(bytes);
            }
            catch (IOException)
            {
            }
        }

        public byte[] ReadExactly(int count)
        {
            var b = new byte[count];
            _stream.ReadExactly(b);
            return b;
        }

        /// <summary>Reads (and drops) whatever comes until the server closes the connection; false after 5 s of silence.</summary>
        public bool ClosedByServer()
        {
            var b = new byte[4096];
            try
            {
                while (true)
                {
                    var n = _stream.Read(b);
                    if (n == 0) return true;
                    Received += n;
                }
            }
            catch (IOException ex)
            {
                return ex.InnerException is not SocketException { SocketErrorCode: SocketError.TimedOut };
            }
        }

        /// <summary>An isochronous URB written as is: the packet count and the (offset, length) pairs need not agree.</summary>
        public void SubmitIsoRaw(uint seq, uint dir, uint endpoint, int transfer, int packets, int[] descriptors)
        {
            var h = new byte[48 + descriptors.Length / 2 * 16];
            BinaryPrimitives.WriteUInt32BigEndian(h, UsbIpWire.CmdSubmit);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), dir);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(16), endpoint);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(24), transfer);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(32), packets);
            for (var i = 0; i < descriptors.Length / 2; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(48 + i * 16), descriptors[i * 2]);
                BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(48 + i * 16 + 4), descriptors[i * 2 + 1]);
            }
            TrySend(h);
        }

        /// <summary>Sends interrupt IN requests as fast as the connection takes them, and reads nothing.</summary>
        public void FloodInputRequests(uint endpoint, int count)
        {
            const int Batch = 1000;
            var h = new byte[48 * Batch];
            for (var sent = 0; sent < count; sent += Batch)
            {
                for (var i = 0; i < Batch; i++)
                {
                    var at = h.AsSpan(i * 48, 48);
                    BinaryPrimitives.WriteUInt32BigEndian(at, UsbIpWire.CmdSubmit);
                    BinaryPrimitives.WriteUInt32BigEndian(at[4..], (uint)(1000 + sent + i));
                    BinaryPrimitives.WriteUInt32BigEndian(at[12..], UsbIpWire.DirIn);
                    BinaryPrimitives.WriteUInt32BigEndian(at[16..], endpoint);
                    BinaryPrimitives.WriteInt32BigEndian(at[24..], 32);
                    BinaryPrimitives.WriteInt32BigEndian(at[32..], -1);
                }
                try
                {
                    _stream.Write(h);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    return; // the server closed the connection
                }
            }
        }

        public uint Import(string busId, out byte[] record)
        {
            var req = new byte[8 + 32];
            UsbIpWire.WriteOpCommon(req, UsbIpWire.OpReqImport, 0);
            UsbIpWire.WriteString(req.AsSpan(8, 32), busId);
            _stream.Write(req);
            var op = new byte[8];
            _stream.ReadExactly(op);
            var status = BinaryPrimitives.ReadUInt32BigEndian(op.AsSpan(4));
            record = new byte[UsbIpWire.DeviceRecordSize];
            if (status == 0) _stream.ReadExactly(record);
            return status;
        }

        public (int Status, byte[] Data) Control(uint seq, byte[] setup, int length)
        {
            Submit(seq, UsbIpWire.DirIn, 0, length, setup, []);
            var (_, status, data) = ReadRet();
            return (status, data);
        }

        public void SubmitIn(uint seq, uint endpoint, int length) => Submit(seq, UsbIpWire.DirIn, endpoint, length, new byte[8], []);

        public void SubmitOut(uint seq, uint endpoint, byte[] data) => Submit(seq, UsbIpWire.DirOut, endpoint, data.Length, new byte[8], data);

        public void Unlink(uint seq, uint victim)
        {
            var h = new byte[48];
            BinaryPrimitives.WriteUInt32BigEndian(h, UsbIpWire.CmdUnlink);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(20), victim);
            _stream.Write(h);
        }

        private void Submit(uint seq, uint dir, uint endpoint, int length, byte[] setup, byte[] data)
        {
            _directions[seq] = dir;
            var h = new byte[48 + data.Length];
            BinaryPrimitives.WriteUInt32BigEndian(h, UsbIpWire.CmdSubmit);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), dir);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(16), endpoint);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(24), length);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(32), -1);
            setup.CopyTo(h, 40);
            data.CopyTo(h, 48);
            _stream.Write(h);
        }

        public (uint Seq, int Status, byte[] Data) ReadRet()
        {
            var h = new byte[48];
            _stream.ReadExactly(h);
            Assert.Equal(UsbIpWire.RetSubmit, BinaryPrimitives.ReadUInt32BigEndian(h));
            var seq = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4));
            var status = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(20));
            var actual = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(24));
            // IN data follows; OUT completions carry the length but no data.
            var data = Array.Empty<byte>();
            if (_directions[seq] == UsbIpWire.DirIn && actual > 0)
            {
                data = new byte[actual];
                _stream.ReadExactly(data);
            }
            return (seq, status, data);
        }

        /// <summary>An isochronous URB: packets of the given lengths (OUT data must fill them).</summary>
        public void SubmitIso(uint seq, uint dir, uint endpoint, int[] lengths, byte[] data)
        {
            _directions[seq] = dir;
            var total = lengths.Sum();
            var h = new byte[48 + data.Length + lengths.Length * 16];
            BinaryPrimitives.WriteUInt32BigEndian(h, UsbIpWire.CmdSubmit);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), dir);
            BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(16), endpoint);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(24), total);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(32), lengths.Length);
            data.CopyTo(h, 48);
            var at = 48 + data.Length;
            var offset = 0;
            foreach (var length in lengths)
            {
                BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(at), offset);
                BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(at + 4), length);
                at += 16;
                offset += length;
            }
            _stream.Write(h);
        }

        /// <summary>RET_SUBMIT of an isochronous URB: sequence, start frame, packed IN data, per-packet actual lengths.</summary>
        public (uint Seq, int StartFrame, byte[] Data, int[] Actual) ReadRetIso()
        {
            var h = new byte[48];
            _stream.ReadExactly(h);
            Assert.Equal(UsbIpWire.RetSubmit, BinaryPrimitives.ReadUInt32BigEndian(h));
            var seq = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4));
            var actual = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(24));
            var frame = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(28));
            var packets = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(32));
            var data = Array.Empty<byte>();
            if (_directions[seq] == UsbIpWire.DirIn && actual > 0)
            {
                data = new byte[actual];
                _stream.ReadExactly(data);
            }
            var d = new byte[packets * 16];
            _stream.ReadExactly(d);
            var lengths = Enumerable.Range(0, packets).Select(i => BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(i * 16 + 8))).ToArray();
            return (seq, frame, data, lengths);
        }

        public (uint Seq, int Status) ReadRetUnlink()
        {
            var h = new byte[48];
            _stream.ReadExactly(h);
            Assert.Equal(UsbIpWire.RetUnlink, BinaryPrimitives.ReadUInt32BigEndian(h));
            return (BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4)), BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(20)));
        }

        public void Dispose()
        {
            _stream.Dispose();
            _client.Dispose();
        }
    }
}

public sealed class EmulationProbeTests
{
    private static SenseBridge.Hid.HidDeviceInfo Sony(string serial) =>
        new($@"\?\hid#{serial}", 0x054C, 0x0CE6, serial, null, null, 1, 5, 3, SenseBridge.Hid.HidBusType.Usb);

    [Fact]
    public void EachEmulationIsJudgedByWhatAnotherProgramSees()
    {
        var xbox = EmulationProbe.From([1], [Sony("SBX1")]);
        Assert.Equal(EmulationVerdict.Ok, EmulationProbe.Judge(EmulationMode.Xbox360, EmulationProbe.From([1], [])));
        Assert.Equal(EmulationVerdict.VirtualMissing, EmulationProbe.Judge(EmulationMode.Xbox360, EmulationProbe.From([], [])));
        Assert.Equal(EmulationVerdict.BothVisible, EmulationProbe.Judge(EmulationMode.DualSense, EmulationProbe.From([], [Sony("SBV1"), Sony("a0ab51c0ffee")])));
        Assert.Equal(EmulationVerdict.Ok, EmulationProbe.Judge(EmulationMode.DualShock4, EmulationProbe.From([], [Sony("025342000001")])));
        Assert.Equal(EmulationVerdict.AsItIs, EmulationProbe.Judge(EmulationMode.Off, xbox));
        var back = EmulationProbeResult.FromJson(xbox.ToJson())!;
        Assert.Equal(xbox.XInputSlots, back.XInputSlots);
        Assert.Equal((xbox.VirtualControllers, xbox.RealControllers), (back.VirtualControllers, back.RealControllers));
        Assert.Null(EmulationProbeResult.FromJson("nonsense"));
    }

    [Theory]
    [InlineData("025342000001", (ushort)0x05C4, EmulationMode.DualShock4)]
    [InlineData("SBV1", (ushort)0x0CE6, EmulationMode.DualSense)]
    public void TheCheckSeesTheVirtualSonyControllers(string serial, ushort productId, EmulationMode mode)
    {
        var virtualOne = Sony(serial) with { ProductId = productId };
        var somethingElse = Sony("KEYPAD") with { ProductId = 0x0268 };
        var seen = EmulationProbe.Run([], (_, _) => [virtualOne, somethingElse]);
        Assert.Equal((1, 0), (seen.VirtualControllers, seen.RealControllers));
        Assert.Equal(EmulationVerdict.Ok, EmulationProbe.Judge(mode, seen));
        Assert.Equal(EmulationVerdict.BothVisible,
            EmulationProbe.Judge(mode, EmulationProbe.Run([], (_, _) => [virtualOne, Sony("AA:BB")])));
    }
}
