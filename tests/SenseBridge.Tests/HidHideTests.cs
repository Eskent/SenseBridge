using SenseBridge.Recovery;
using SenseBridge.Virtual;

namespace SenseBridge.Tests;

/// <summary>HidHide changes are journalled first and taken back exactly — on switch-off, after a crash, by Panic restore.</summary>
public sealed class HidHideTests : IDisposable
{
    private const string Pad = @"HID\VID_054C&PID_0CE6&MI_03\7&1A2B3C4D&0&0000";
    private const string Other = @"HID\VID_046D&PID_C52B&MI_02\7&ABC&0&0000";
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"sb-journal-{Guid.NewGuid():N}.json");
    private static readonly string Exe = Environment.ProcessPath!;

    [Fact]
    public void HideAllowsSenseBridgeHidesThePadAndTurnsHidingOn()
    {
        var driver = new FakeHidHide { Devices = [Other], Apps = [@"\Device\HarddiskVolume9\Tools\other.exe"] };
        var service = Service(driver, out var journal);

        var id = service.Hide([Pad], Exe);

        Assert.NotNull(id);
        Assert.Equal([Other, Pad], driver.Devices);
        Assert.Equal(2, driver.Apps.Count);
        Assert.EndsWith(Path.GetFileName(Exe), driver.Apps[1], StringComparison.OrdinalIgnoreCase);
        Assert.True(driver.Active);
        Assert.Single(journal.Entries);
    }

    [Fact]
    public void RestoreTakesBackExactlyWhatWasAdded()
    {
        var driver = new FakeHidHide { Devices = [Other], Apps = [@"\Device\HarddiskVolume9\Tools\other.exe"] };
        var service = Service(driver, out var journal);
        var id = service.Hide([Pad], Exe)!;

        Assert.True(service.Restore(id));

        Assert.Equal([Other], driver.Devices);
        Assert.Equal([@"\Device\HarddiskVolume9\Tools\other.exe"], driver.Apps);
        Assert.False(driver.Active);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void WhatWasAlreadyThereStays()
    {
        var driver = new FakeHidHide { Devices = [Pad], Active = true };
        var service = Service(driver, out _);
        driver.Apps = [Win32DevicePath()];

        Assert.Null(service.Hide([Pad], Exe)); // nothing to change, nothing to journal
        Assert.Equal([Pad], driver.Devices);
        Assert.True(driver.Active);
    }

    [Fact]
    public void InverseModeLeavesTheAppListAlone()
    {
        var driver = new FakeHidHide { Inverse = true };
        var service = Service(driver, out _);
        service.Hide([Pad], Exe);
        Assert.Empty(driver.Apps);
        Assert.Equal([Pad], driver.Devices);
    }

    [Fact]
    public void ACrashIsRolledBackOnTheNextStart()
    {
        var driver = new FakeHidHide();
        var service = Service(driver, out _);
        service.Hide([Pad], Exe);
        // The process dies here. The next start builds a new journal from the file and reverts everything.
        var nextRun = new SystemJournal(_journalPath);
        nextRun.RegisterHandler(new HidHideService(driver, nextRun));

        var (reverted, failed) = nextRun.RevertAll("previous run did not exit cleanly");

        Assert.Equal((1, 0), (reverted, failed));
        Assert.Empty(driver.Devices);
        Assert.Empty(driver.Apps);
        Assert.False(driver.Active);
    }

    [Fact]
    public void ACrashBeforeTheChangeIsHarmless()
    {
        // The entry is written before the change; if the change never happened, reverting it must not touch others.
        var driver = new FakeHidHide { Devices = [Other] };
        var journal = new SystemJournal(_journalPath);
        journal.RegisterHandler(new HidHideService(driver, journal));
        journal.Record(HidHideService.Kind, """{"DevicesAdded":["HID\\VID_054C&PID_0CE6&MI_03\\x"],"AppAdded":null,"Activated":true}""");

        journal.RevertAll("test");

        Assert.Equal([Other], driver.Devices);
        Assert.False(driver.Active);
    }

    [Fact]
    public void AnUninstalledHidHideCountsAsRestored()
    {
        var driver = new FakeHidHide();
        var service = Service(driver, out var journal);
        var id = service.Hide([Pad], Exe)!;
        driver.Installed = false;
        Assert.True(service.Restore(id));
        Assert.Empty(journal.Entries);
    }

    private HidHideService Service(FakeHidHide driver, out SystemJournal journal)
    {
        journal = new SystemJournal(_journalPath);
        var service = new HidHideService(driver, journal);
        journal.RegisterHandler(service);
        return service;
    }

    private static string Win32DevicePath() => Win32Device.DosDevicePath(Exe)!;

    public void Dispose() => File.Delete(_journalPath);

    private sealed class FakeHidHide : IHidHideDriver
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
}
