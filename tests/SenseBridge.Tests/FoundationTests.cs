using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Hid;
using SenseBridge.Logging;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Threading;

namespace SenseBridge.Tests;

public class PrivacyMaskerTests
{
    private static readonly PrivacyMasker Masker = new("alex", "DESK-PC");

    [Theory]
    [InlineData("MAC A0:B1:C2:D3:E4:F5 ok", "MAC XX:XX:XX:XX:E4:F5 ok")]
    [InlineData("mac a0-b1-c2-d3-e4-f5", "mac XX-XX-XX-XX-e4-f5")]
    [InlineData(@"saved to C:\Users\alex\AppData\Local\x.txt", @"saved to %USERPROFILE%\AppData\Local\x.txt")]
    [InlineData("C:/Users/Someone Else/x", "%USERPROFILE%/x")]
    [InlineData(@"image \Device\HarddiskVolume3\Users\Someone Else\game.exe", @"image %USERPROFILE%\game.exe")]
    [InlineData("user alex on DESK-PC", "user <user> on <pc>")]
    public void MasksPersonalData(string input, string expected) => Assert.Equal(expected, Masker.Mask(input));

    [Fact]
    public void KeepsOrdinaryText()
    {
        const string text = "report 0x31 · 78 bytes · 01 80 7F 00 FF · alexandrite";
        Assert.Equal(text, Masker.Mask(text));
    }

    [Fact]
    public void MasksRegisteredSecrets()
    {
        var m = new PrivacyMasker(null, null);
        m.RegisterSecret("a0b1c2d3e4f5");
        Assert.Equal("serial <serial>", m.Mask("serial A0B1C2D3E4F5"));
    }

    [Fact]
    public void DisabledMaskerPassesThrough()
    {
        var m = new PrivacyMasker("alex", null) { Enabled = false };
        Assert.Equal("alex", m.Mask("alex"));
    }
}

public class StateSnapshotTests
{
    private struct Pair
    {
        public long A;
        public long B; // always equal to A in every published value
    }

    [Fact]
    public async Task ReadersNeverSeeTornValues()
    {
        var snap = new StateSnapshot<Pair>();
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        // A dedicated writer thread, like the controller reader; the 300 ms window starts once it runs
        // (a pool task may not get a thread in time on a busy 2-core CI runner).
        var writer = Task.Factory.StartNew(() =>
        {
            started.Set();
            long i = 0;
            while (!stop.IsCancellationRequested)
            {
                i++;
                snap.Write(new Pair { A = i, B = i });
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        stop.CancelAfter(TimeSpan.FromMilliseconds(300));
        var torn = 0;
        long last = 0;
        while (!stop.IsCancellationRequested)
        {
            var p = snap.Read();
            if (p.A != p.B) torn++;
            Assert.True(p.A >= last);
            last = p.A;
        }
        await writer;
        Assert.Equal(0, torn);
        Assert.True(snap.Version > 0);
    }
}

public class SessionLogTests
{
    [Fact]
    public void ParsesHeaderAndRecordsAndSkipsGarbage()
    {
        var log = SessionLog.Parse(
        [
            "# SenseBridge session log v2",
            "# kind=DualSenseEdge transport=Bluetooth",
            "+0.000  IN  31 01 02",
            "+4.000  OUT 31 10",
            "garbage line",
            "+x  IN  01",
            "+8.5  IN  zz 01",
            "+12.000  IN  01 02",
        ]);
        Assert.Equal(ControllerKind.DualSenseEdge, log.Kind);
        Assert.Equal(Transport.Bluetooth, log.Transport);
        Assert.Equal(3, log.Records.Count);
        Assert.Equal(2, log.Inputs.Count);
        Assert.Equal(new byte[] { 0x31, 0x01, 0x02 }, log.Inputs[0].Data);
        Assert.Equal(12.0, log.Inputs[1].TimeMs);
    }

    [Fact]
    public void V1FileNameGivesKindAndTransport()
    {
        var log = SessionLog.Parse(["+0.0  IN  01"], "session-20261219-020303-DualShock4-Bluetooth.txt");
        Assert.Equal(ControllerKind.DualShock4, log.Kind);
        Assert.Equal(Transport.Bluetooth, log.Transport);
    }

    [Fact]
    public void DemoSessionParsesAsValidDualSenseInput()
    {
        using var w = new StringWriter();
        DemoSession.Write(w, seconds: 2.1);
        var log = SessionLog.Parse(w.ToString().Split('\n'));
        Assert.Equal(512, log.Inputs.Count); // rounded to whole 256-report sequence cycles

        var p = new DualSenseProtocol(ControllerKind.DualSense, Transport.Usb);
        var s = new ControllerState();
        var sawButton = false;
        foreach (var r in log.Inputs)
        {
            Assert.True(p.TryParseInput(r.Data, ref s));
            Assert.Equal(85, s.BatteryPercent);
            sawButton |= s.Buttons != Buttons.None;
        }
        Assert.True(sawButton);
    }

    [Fact]
    public void SimulatedDeviceReplaysInOrderAndLoops()
    {
        var inputs = new List<SessionRecord>
        {
            new(0, ReportDirection.In, [1]),
            new(1, ReportDirection.In, [2]),
            new(2, ReportDirection.In, [3]),
        };
        var info = new HidDeviceInfo("sim://t", SonyIds.Vendor, SonyIds.DualSense, null, null, null, 1, 5, -1, HidBusType.Usb);
        using var dev = new SimulatedHidDevice(info, inputs);
        var buf = new byte[8];
        var seen = new List<byte>();
        while (seen.Count < 6)
        {
            if (dev.Read(buf, 50) > 0) seen.Add(buf[0]);
        }
        Assert.Equal(new byte[] { 1, 2, 3, 1, 2, 3 }, seen);
        Assert.Equal(0, dev.GetFeature(buf));
    }
}

public class LatencyHistogramTests
{
    [Fact]
    public void PercentilesAreWithinBucketResolution()
    {
        var h = new LatencyHistogram();
        for (var i = 0; i < 99; i++) h.RecordMilliseconds(1.0);
        h.RecordMilliseconds(10.0);
        var s = h.Snapshot();
        Assert.Equal(100, s.Count);
        Assert.InRange(s.P50Ms, 1.0, 1.1);
        Assert.InRange(s.P99Ms, 1.0, 1.1);
        Assert.InRange(s.MaxMs, 9.99, 10.01);
    }
}

public class CaptureOptionsTests
{
    [Fact]
    public void WithoutCaptureThereIsNoCaptureMode() => Assert.Null(CaptureOptions.Parse(["--demo"]));

    [Fact]
    public void DefaultsCoverBothLanguagesAndTheUsualSizes()
    {
        var o = CaptureOptions.Parse(["--demo", "--capture", "shots"])!;
        Assert.Equal(["en", "uk"], o.Languages);
        Assert.Equal(CaptureOptions.DefaultSizes, o.Sizes);
        Assert.Equal([1.0], o.Scales);
        Assert.True(Path.IsPathFullyQualified(o.Directory));
    }

    [Fact]
    public void SizesScalesAndLanguagesCanBeChosen()
    {
        var o = CaptureOptions.Parse(["--capture", "x", "--capture-sizes", "1360x900, 1040X660", "--capture-scales", "1,1.5", "--capture-langs", "uk,pseudo"])!;
        Assert.Equal([(1360, 900), (1040, 660)], o.Sizes);
        Assert.Equal([1.0, 1.5], o.Scales);
        Assert.Equal(["uk", "pseudo"], o.Languages);
    }

    [Theory]
    [InlineData("--capture-sizes", "1360")]
    [InlineData("--capture-sizes", "99999x10")]
    [InlineData("--capture-scales", "9")]
    [InlineData("--capture-scales", "big")]
    public void BadValuesSaySo(string option, string value) =>
        Assert.Throws<FormatException>(() => CaptureOptions.Parse(["--capture", "x", option, value]));
}

public class FailureCodeTests
{
    [Fact]
    public void EachFailureGetsACodeTheWindowCanWord()
    {
        Assert.Equal(FailureCode.Timeout, FailureCode.Of(new TimeoutException()));
        Assert.Equal(FailureCode.Port, FailureCode.Of(new System.Net.Sockets.SocketException()));
        Assert.Equal(FailureCode.AudioBusy, FailureCode.Of(System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x8889000A))!));
        Assert.Equal(FailureCode.AudioGone, FailureCode.Of(System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x88890004))!));
        Assert.Equal(FailureCode.Denied, FailureCode.Of(new System.ComponentModel.Win32Exception(5)));
        Assert.Equal(FailureCode.Refused, FailureCode.Of(new System.ComponentModel.Win32Exception(87)));
        Assert.Equal(FailureCode.Unknown, FailureCode.Of(new InvalidOperationException("anything")));
    }
}

public class ProblemReportTests
{
    [Fact]
    public void TheFormAddressCarriesOnlyVersionAndWindows()
    {
        var url = ProblemReport.Url("0.1.0-preview.4", "Windows 11 25H2 (26200)");
        Assert.Equal("https://github.com/Eskent/SenseBridge/issues/new?template=bug_report.yml&version=0.1.0-preview.4&windows=Windows%2011%2025H2%20%2826200%29", url);
        Assert.StartsWith("Windows 1", ProblemReport.WindowsVersion());
    }
}

public class UpdateCheckTests
{
    private const string Releases = """
        [
          {"tag_name":"v0.1.0-preview.10","draft":true,"html_url":"https://github.com/Eskent/SenseBridge/releases/tag/v0.1.0-preview.10"},
          {"tag_name":"v0.1.0-preview.5","draft":false,"html_url":"https://github.com/Eskent/SenseBridge/releases/tag/v0.1.0-preview.5"},
          {"tag_name":"v0.1.0-preview.4","draft":false,"html_url":"https://github.com/Eskent/SenseBridge/releases/tag/v0.1.0-preview.4"},
          {"tag_name":"v9.9.9","draft":false,"html_url":"https://evil.example/releases/v9.9.9"}
        ]
        """;

    [Fact]
    public void ANewerPreviewIsFoundAndADraftOrForeignPageIsNot()
    {
        var newer = UpdateCheck.Newest(Releases, "0.1.0-preview.4+abc123");
        Assert.Equal(new ReleaseInfo("0.1.0-preview.5", "https://github.com/Eskent/SenseBridge/releases/tag/v0.1.0-preview.5"), newer);
        Assert.Null(UpdateCheck.Newest(Releases, "0.1.0-preview.5"));
    }

    [Fact]
    public void AReleaseRunsNoPreviewsAndOrderIsSemantic()
    {
        Assert.Null(UpdateCheck.Newest(Releases, "0.1.0")); // previews are not offered to a release
        var p = (string s) => UpdateCheck.Parse(s)!.Value;
        Assert.True(UpdateCheck.Compare(p("0.1.0-preview.10"), p("0.1.0-preview.9")) > 0);
        Assert.True(UpdateCheck.Compare(p("0.1.0"), p("0.1.0-preview.9")) > 0);
        Assert.True(UpdateCheck.Compare(p("0.2.0-preview.1"), p("0.1.0")) > 0);
        Assert.Null(UpdateCheck.Parse("not a version"));
    }
}
