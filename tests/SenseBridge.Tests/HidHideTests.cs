using SenseBridge.Recovery;
using SenseBridge.Virtual;

namespace SenseBridge.Tests;

/// <summary>
/// HidHide changes are journalled first and taken back exactly — on switch-off, after a crash, by Panic restore — and a
/// HidHide held by its settings app is never taken for an uninstalled one.
/// </summary>
public sealed class HidHideTests : IDisposable
{
    private const string Pad = @"HID\VID_054C&PID_0CE6&MI_03\7&1A2B3C4D&0&0000";
    private const string Pad2 = @"HID\VID_054C&PID_0CE6&MI_03\7&2B3C4D5E&0&0000";
    private const string Other = @"HID\VID_046D&PID_C52B&MI_02\7&ABC&0&0000";
    private const string OtherApp = @"\Device\HarddiskVolume9\Tools\other.exe";
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"sb-journal-{Guid.NewGuid():N}.json");
    private static readonly string Exe = Environment.ProcessPath!;

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(_journalPath)!, Path.GetFileName(_journalPath) + "*"))
            File.Delete(file);
    }

    [Fact]
    public void HideAllowsSenseBridgeHidesThePadAndTurnsHidingOn()
    {
        var driver = new FakeHidHideDriver { Devices = [Other], Apps = [OtherApp] };
        var service = Service(driver, out var journal);

        Assert.NotNull(service.Hide([Pad], Exe));

        Assert.Equal([Other, Pad], driver.Devices);
        Assert.Equal(2, driver.Apps.Count);
        Assert.EndsWith(Path.GetFileName(Exe), driver.Apps[1], StringComparison.OrdinalIgnoreCase);
        Assert.True(driver.Active);
        Assert.Equal(2, journal.Entries.Count); // the controller, and what all controllers share
    }

    [Fact]
    public void RestoreTakesBackExactlyWhatWasAdded()
    {
        var driver = new FakeHidHideDriver { Devices = [Other], Apps = [OtherApp] };
        var service = Service(driver, out var journal);
        var lease = service.Hide([Pad], Exe)!;

        Assert.True(service.Restore(lease));

        Assert.Equal([Other], driver.Devices);
        Assert.Equal([OtherApp], driver.Apps);
        Assert.False(driver.Active);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void WhatWasAlreadyThereStays()
    {
        var driver = new FakeHidHideDriver { Devices = [Pad], Active = true };
        var service = Service(driver, out var journal);
        driver.Apps = [Win32DevicePath()];

        var lease = service.Hide([Pad], Exe);
        Assert.NotNull(lease); // the controller is hidden, just not by us
        Assert.Empty(journal.Entries);
        Assert.True(service.Restore(lease));
        Assert.Equal([Pad], driver.Devices);
        Assert.True(driver.Active);
    }

    [Fact]
    public void InverseModeLeavesTheAppListAlone()
    {
        var driver = new FakeHidHideDriver { Inverse = true };
        var service = Service(driver, out _);
        service.Hide([Pad], Exe);
        Assert.Empty(driver.Apps);
        Assert.Equal([Pad], driver.Devices);
    }

    [Fact]
    public void TheSharedChangesGoWithTheLastController()
    {
        var driver = new FakeHidHideDriver();
        var service = Service(driver, out var journal);
        var a = service.Hide([Pad], Exe)!;
        var b = service.Hide([Pad2], Exe)!;

        Assert.True(service.Restore(a));
        Assert.Equal([Pad2], driver.Devices);
        Assert.True(driver.Active);
        Assert.Single(driver.Apps);

        Assert.True(service.Restore(b));
        Assert.Empty(driver.Devices);
        Assert.False(driver.Active);
        Assert.Empty(driver.Apps);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void ACrashIsRolledBackOnTheNextStart()
    {
        var driver = new FakeHidHideDriver();
        var service = Service(driver, out _);
        service.Hide([Pad], Exe);
        // The process dies here. The next start (another process) reverts everything.
        using var nextRun = new SystemJournal(_journalPath, new JournalOptions { Owner = (1, DateTime.UnixEpoch), IsAlive = (_, _) => false });
        nextRun.RegisterHandler(new HidHideService(driver, nextRun));

        Assert.Equal((2, 0), nextRun.RevertAll("previous run did not exit cleanly"));
        Assert.Empty(driver.Devices);
        Assert.Empty(driver.Apps);
        Assert.False(driver.Active);
    }

    [Fact]
    public void ACrashBeforeTheChangeIsHarmless()
    {
        // The entry is written before the change; if the change never happened, reverting it must not touch others.
        var driver = new FakeHidHideDriver { Devices = [Other] };
        using var journal = new SystemJournal(_journalPath);
        journal.RegisterHandler(new HidHideService(driver, journal));
        journal.Record(HidHideService.Kind, """{"DevicesAdded":["HID\\VID_054C&PID_0CE6&MI_03\\x"],"AppAdded":null,"Activated":true}""");

        journal.RevertAll("test");

        Assert.Equal([Other], driver.Devices);
        Assert.False(driver.Active);
    }

    [Fact]
    public void AnUninstalledHidHideCountsAsRestored()
    {
        var driver = new FakeHidHideDriver();
        var service = Service(driver, out var journal);
        var lease = service.Hide([Pad], Exe)!;
        driver.State = HidHideState.NotInstalled;
        Assert.True(service.Restore(lease));
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void WithoutHidHideNothingIsHiddenOrJournalled()
    {
        var driver = new FakeHidHideDriver { State = HidHideState.NotInstalled };
        var service = Service(driver, out var journal);
        Assert.Null(service.Hide([Pad], Exe));
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void ABusyHidHideRefusesToHideAndChangesNothing()
    {
        var driver = new FakeHidHideDriver { State = HidHideState.Busy };
        var service = Service(driver, out var journal);
        Assert.Throws<HidHideBusyException>(() => service.Hide([Pad], Exe));
        Assert.Empty(journal.Entries);
        Assert.Empty(driver.Devices);
        Assert.False(driver.Active);
    }

    [Fact]
    public void ABusyHidHideKeepsTheRestoreUntilItIsFree()
    {
        var driver = new FakeHidHideDriver();
        var service = Service(driver, out var journal);
        var blocked = 0;
        service.RestoreBlocked += () => blocked++;
        var lease = service.Hide([Pad], Exe)!;

        driver.State = HidHideState.Busy;
        Assert.False(service.Restore(lease));
        Assert.True(blocked > 0);
        Assert.True(service.HasPending);
        Assert.Equal(2, journal.Entries.Count); // not forgotten
        Assert.Equal([Pad], driver.Devices);

        Assert.False(service.RetryPending()); // still busy
        driver.State = HidHideState.Ready;
        Assert.True(service.RetryPending());
        Assert.Empty(driver.Devices);
        Assert.False(driver.Active);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void ABusyHidHideAtTheNextStartKeepsTheEntry()
    {
        var driver = new FakeHidHideDriver();
        Service(driver, out _).Hide([Pad], Exe);
        driver.State = HidHideState.Busy;
        using var nextRun = new SystemJournal(_journalPath, new JournalOptions { Owner = (1, DateTime.UnixEpoch), IsAlive = (_, _) => false });
        nextRun.RegisterHandler(new HidHideService(driver, nextRun));

        Assert.Equal((0, 2), nextRun.RevertAll("start"));
        Assert.Equal(2, nextRun.Entries.Count);

        driver.State = HidHideState.Ready;
        Assert.Equal((2, 0), nextRun.RevertAll("retry"));
        Assert.Empty(driver.Devices);
    }

    [Fact]
    public void ARecoveredEntryShowsTheControllerAtOnceAndAsksAboutTheRest()
    {
        var driver = new FakeHidHideDriver();
        var service = Service(driver, out var first);
        service.Hide([Pad], Exe); // the shared entry, then Pad; after Pad2 the backup knows those two, not Pad2
        service.Hide([Pad2], Exe);
        first.Dispose();
        File.WriteAllText(_journalPath, "damaged");

        using var journal = new SystemJournal(_journalPath, new JournalOptions { Owner = (1, DateTime.UnixEpoch), IsAlive = (_, _) => false });
        journal.RegisterHandler(new HidHideService(driver, journal));
        journal.RevertAll("start");

        Assert.Equal([Pad2], driver.Devices); // the backup did not know about Pad2: it stays as it is
        Assert.DoesNotContain(Pad, driver.Devices);
        Assert.True(driver.Active); // hiding on and the allow-list wait for the user
        var waiting = Assert.Single(journal.RecoveredEntries);

        journal.RevertRecovered();
        Assert.False(driver.Active);
        Assert.Empty(driver.Apps);
        Assert.Empty(journal.Entries);
        Assert.NotNull(waiting);
    }

    [Fact]
    public void ControllersHiddenBySomeoneElseAreOnlyOffered()
    {
        var driver = new FakeHidHideDriver { Devices = [Pad2, Other], Active = true };
        var service = Service(driver, out _);
        service.Hide([Pad], Exe);

        Assert.Equal([Pad2], service.HiddenByOthers());
        Assert.True(service.ShowToGames([Pad2]));
        Assert.Equal([Other, Pad], driver.Devices);
        Assert.Empty(service.HiddenByOthers());

        driver.Active = false;
        driver.Devices = [Pad2];
        Assert.Empty(service.HiddenByOthers()); // hiding is off: nothing is hidden from games
    }

    [Theory]
    [InlineData(@"HID\VID_054C&PID_0CE6&MI_03\7&1A2B3C4D&0&0000", true)]
    [InlineData(@"USB\VID_054C&PID_09CC\5&1234&0&2", true)]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0ce6\9&abc&0&0000", true)]
    [InlineData(@"HID\VID_046D&PID_C52B&MI_02\7&ABC&0&0000", false)]
    public void SonyControllersAreRecognised(string instance, bool sony) =>
        Assert.Equal(sony, HidHideService.IsSonyController(instance));

    [Fact]
    public void HidingAgainFirstClearsWhatADeadHostLeftSoARetryCannotUndoTheNewHiding()
    {
        var driver = new FakeHidHideDriver();
        // A host that died while HidHide was busy left its entries; the controller is still hidden by them.
        using (var dead = new SystemJournal(_journalPath, new JournalOptions { Owner = (1, DateTime.UnixEpoch) }))
        {
            var old = new HidHideService(driver, dead);
            dead.RegisterHandler(old);
            old.Hide([Pad], Exe);
        }
        using var journal = new SystemJournal(_journalPath, new JournalOptions { IsAlive = (pid, _) => pid != 1 });
        var service = new HidHideService(driver, journal);
        journal.RegisterHandler(service);

        Assert.NotNull(service.Hide([Pad], Exe));
        journal.RevertAll("retry while emulation runs", includeOwn: false); // what the host's retry does
        Assert.Equal([Pad], driver.Devices);
        Assert.True(driver.Active);
        Assert.All(journal.Entries, e => Assert.Equal(Environment.ProcessId, e.OwnerPid));
    }

    [Fact]
    public void ARecoveredEntryWaitsWhileEmulationRuns()
    {
        var driver = new FakeHidHideDriver();
        var first = Service(driver, out var writer);
        first.Hide([Pad], Exe);
        first.Hide([Pad2], Exe);
        writer.Dispose();
        File.WriteAllText(_journalPath, "damaged");
        driver.Devices = [];
        driver.Active = false;
        driver.Apps = [];

        using var journal = new SystemJournal(_journalPath);
        var service = new HidHideService(driver, journal);
        journal.RegisterHandler(service);
        service.Hide([Pad], Exe); // emulation runs again
        Assert.Equal((0, 2), journal.RevertRecovered()); // both recovered entries wait while emulation runs
        Assert.True(driver.Active);
        Assert.Contains(Pad, driver.Devices);
    }

    private HidHideService Service(FakeHidHideDriver driver, out SystemJournal journal)
    {
        journal = new SystemJournal(_journalPath);
        var service = new HidHideService(driver, journal);
        journal.RegisterHandler(service);
        return service;
    }

    private static string Win32DevicePath() => Win32Device.DosDevicePath(Exe)!;
}
