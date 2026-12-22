using SenseBridge.Devices;
using SenseBridge.Recovery;
using SenseBridge.Threading;

namespace SenseBridge.Tests;

/// <summary>Whatever ends SenseBridge, the system is left as it was: session end, crashes, loops after sleep, odd handlers.</summary>
public sealed class ShutdownTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "sb-shutdown-" + Guid.NewGuid().ToString("N"), "journal.json");

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private sealed class Handler(string kind) : IRollbackHandler
    {
        public int Reverted { get; private set; }
        public string Kind { get; } = kind;

        public bool Revert(JournalEntry entry)
        {
            Reverted++;
            return true;
        }
    }

    [Fact]
    public void ACancelledShutdownUndoesNothingAndARealOneUndoesEverything()
    {
        using var journal = new SystemJournal(_path);
        var hidHide = new Handler("hidhide");
        var mic = new Handler("mic-mute");
        journal.RegisterHandler(hidHide);
        journal.RegisterHandler(mic);
        journal.Record("hidhide", "pad");
        journal.Record("mic-mute", "mic");
        var sessionEnd = new SessionEnd(journal);

        Assert.True(SessionEnd.OnQuery()); // Windows only asks: emulation goes on
        sessionEnd.OnEnd(ending: false); // and then cancelled
        Assert.Equal(2, journal.Entries.Count);
        Assert.False(sessionEnd.Ended);

        sessionEnd.OnEnd(ending: true);
        Assert.True(sessionEnd.Ended);
        Assert.Empty(journal.Entries);
        Assert.Equal((1, 1), (hidHide.Reverted, mic.Reverted));

        sessionEnd.OnEnd(ending: true); // Windows may send it again
        Assert.Equal(1, hidHide.Reverted);
    }

    [Fact]
    public void ARecordedChangeIsAnnouncedOnceItIsOnDisk()
    {
        using var journal = new SystemJournal(_path);
        var seen = -1;
        journal.Recorded += () => seen = journal.Entries.Count;
        journal.Record("k", "d");
        Assert.Equal(1, seen);
    }

    [Fact]
    public void AFixedRateLoopCarriesOnAfterSleepInsteadOfBursting()
    {
        var pacer = new FixedRatePacer(1000.0 / 60);
        Assert.Equal(1000.0 / 60, pacer.Next(0), 6);
        Assert.Equal(2000.0 / 60, pacer.Next(17), 6);

        // Asleep for 30 s: the next deadline is now, not 1800 ticks ago.
        Assert.Equal(30_000, pacer.Next(30_000), 6);
        Assert.Equal(30_000 + 1000.0 / 60, pacer.Next(30_001), 6);
        Assert.Equal(1, pacer.Resyncs);

        // A little late is caught up as usual.
        var late = new FixedRatePacer(10);
        late.Next(0);
        Assert.Equal(20, late.Next(50));
        Assert.Equal(0, late.Resyncs);
    }

    [Fact]
    public void ControllersAreLetGoForAnotherUserAndFoundAgainAfter()
    {
        var source = new SimulatedDeviceSource(TestSupport.DualSenseLog(), "pad-a");
        using var manager = new DeviceManager([source]);
        var disconnects = 0;
        manager.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        manager.Scan();
        Assert.Single(manager.Sessions);

        manager.Pause();
        Assert.Equal(1, disconnects);
        Assert.Empty(manager.Sessions);
        manager.Scan(); // a hotplug notice meanwhile changes nothing
        Assert.Empty(manager.Sessions);

        manager.Resume();
        Assert.True(TestSupport.WaitUntil(() => manager.Sessions.Count == 1));
    }

    [Fact]
    public void AnErrorInADisconnectHandlerDoesNotEndTheProcess()
    {
        var source = new SimulatedDeviceSource(TestSupport.DualSenseLog(), "pad-a");
        using var manager = new DeviceManager([source]);
        var calls = 0;
        manager.Disconnected += (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("a handler that fails");
        };
        manager.Scan();
        source.Unplug();
        Assert.True(TestSupport.WaitUntil(() => Volatile.Read(ref calls) == 1));
        Assert.Empty(manager.Sessions);
    }
}
