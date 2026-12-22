using SenseBridge.Audio;
using SenseBridge.Diagnostics;
using SenseBridge.Virtual;

namespace SenseBridge.Tests;

/// <summary>HidHide's settings in memory; <see cref="State"/> plays its settings app holding it, or an uninstall.</summary>
internal sealed class FakeHidHideDriver : IHidHideDriver
{
    private List<string> _apps = [];
    private List<string> _devices = [];
    private bool _active;

    public HidHideState State { get; set; } = HidHideState.Ready;

    /// <summary>The settings as they are, without the busy check (for assertions and setup).</summary>
    public List<string> Apps { get => _apps; set => _apps = value; }
    public List<string> Devices { get => _devices; set => _devices = value; }
    public bool Active { get => _active; set => _active = value; }
    public bool Inverse { get; set; }

    public IReadOnlyList<string> GetAllowedApps() => Check<List<string>>([.. _apps]);
    public void SetAllowedApps(IReadOnlyList<string> apps) => _apps = Check<List<string>>([.. apps]);
    public IReadOnlyList<string> GetHiddenDevices() => Check<List<string>>([.. _devices]);
    public void SetHiddenDevices(IReadOnlyList<string> devices) => _devices = Check<List<string>>([.. devices]);
    public bool GetActive() => Check(_active);
    public void SetActive(bool on) => _active = Check(on);
    public bool GetInverse() => Check(Inverse);

    private T Check<T>(T value) => State switch
    {
        HidHideState.Busy => throw new HidHideBusyException(),
        HidHideState.NotInstalled => throw new System.ComponentModel.Win32Exception(2),
        _ => value,
    };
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
