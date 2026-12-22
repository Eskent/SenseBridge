using SenseBridge.Audio;
using SenseBridge.Diagnostics;
using SenseBridge.Virtual;

namespace SenseBridge.Tests;

/// <summary>HidHide's settings in memory.</summary>
internal sealed class FakeHidHideDriver : IHidHideDriver
{
    public List<string> Apps { get; set; } = [];
    public List<string> Devices { get; set; } = [];
    public bool Active { get; set; }
    public bool Inverse { get; set; }
    public bool Installed { get; set; } = true;

    public bool Available => Installed;
    public IReadOnlyList<string> GetAllowedApps() => [.. Apps];
    public void SetAllowedApps(IReadOnlyList<string> apps) => Apps = [.. apps];
    public IReadOnlyList<string> GetHiddenDevices() => [.. Devices];
    public void SetHiddenDevices(IReadOnlyList<string> devices) => Devices = [.. devices];
    public bool GetActive() => Active;
    public void SetActive(bool on) => Active = on;
    public bool GetInverse() => Inverse;
}

/// <summary>Recording devices in memory: id → muted.</summary>
internal sealed class FakeMicrophoneSet : IMicrophones
{
    public Dictionary<string, bool> Muted { get; } = [];
    public IReadOnlyList<string> Defaults() => [.. Muted.Keys];
    public bool? IsMuted(string id) => Muted.TryGetValue(id, out var m) ? m : null;

    public bool SetMute(string id, bool muted)
    {
        if (!Muted.ContainsKey(id)) return false;
        Muted[id] = muted;
        return true;
    }
}

/// <summary>Shared helpers: simulated controllers and copies of files written by older versions.</summary>
internal static class TestSupport
{
    /// <summary>A short DualSense USB session: neutral sticks, no buttons, one report every 4 ms.</summary>
    public static SessionLog DualSenseLog(int reports = 25)
    {
        var lines = new List<string> { "# kind=DualSense transport=Usb" };
        for (var i = 0; i < reports; i++)
        {
            var report = new byte[64];
            report[0] = 0x01;
            report[1] = report[2] = report[3] = report[4] = 0x80;
            report[8] = 0x08; // D-pad released
            lines.Add($"+{i * 4}.000  IN  " + Convert.ToHexString(report).Chunk(2).Select(c => new string(c)).Aggregate((a, b) => a + " " + b));
        }
        return SessionLog.Parse(lines);
    }

    /// <summary>
    /// A fresh copy of the files SenseBridge 0.1.0-preview.3 wrote (<c>Fixtures/preview3</c>: settings, two profiles and
    /// a journal left by a crash with the controller hidden and the microphone muted). Delete the folder when done.
    /// </summary>
    public static string CopyPreview3Files()
    {
        var target = Path.Combine(Path.GetTempPath(), "sb-p3-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "preview3");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        return target;
    }

    /// <summary>Waits for a condition that another thread makes true.</summary>
    public static bool WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) return false;
            Thread.Sleep(10);
        }
        return true;
    }
}
