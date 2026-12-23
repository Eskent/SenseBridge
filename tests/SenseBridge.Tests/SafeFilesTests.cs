using SenseBridge.Profiles;
using SenseBridge.Recovery;
using SenseBridge.Settings;

namespace SenseBridge.Tests;

/// <summary>
/// No file in the data folders can keep SenseBridge from starting or lose what it must undo: broken, hand-edited,
/// busy and newer files, and a journal shared by several processes.
/// </summary>
public sealed class SafeFilesTests : IDisposable
{
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(200);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-files-" + Guid.NewGuid().ToString("N"));

    public SafeFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(@"C:\Users\Public\SenseBridge-diagnostics.zip", true)]
    [InlineData(@"C:\a.ZIP", true)]
    [InlineData(@"C:/Users/Public/a.zip", true)]
    [InlineData(@"\??\UNC\host\share\a.zip", false)]
    [InlineData(@"\??\C:\a.zip", false)]
    [InlineData(@"\/host/share/a.zip", false)]
    [InlineData(@"/\host\share\a.zip", false)]
    [InlineData(@"C:\a.zip\..\b.exe", false)]
    [InlineData(@"\\server\share\a.zip", false)]
    [InlineData(@"\\?\C:\a.zip", false)]
    [InlineData(@"\\.\PhysicalDrive0", false)]
    [InlineData(@"//server/share/a.zip", false)]
    [InlineData("a.zip", false)]
    [InlineData(@"C:a.zip", false)]
    [InlineData(@"C:\a.exe", false)]
    [InlineData("C:\\a\0.zip", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyFullLocalPathsWithTheRightExtension(string? path, bool ok) => Assert.Equal(ok, LocalFile.Is(path, ".zip"));

    /// <summary>Holds a file open with no sharing, like an antivirus scan or a sync client, for <paramref name="ms"/>.</summary>
    private static Task Hold(string path, int ms)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // A thread of its own: on a small PC the pool is busy with other tests and would let go of the file too late.
        return Task.Factory.StartNew(() =>
        {
            Thread.Sleep(ms);
            stream.Dispose();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // ── AtomicFile ──

    [Fact]
    public async Task ABusyFileIsReadOnceTheOtherProgramLetsGo()
    {
        var path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, "hello");
        var held = Hold(path, 300);
        Assert.Equal("hello", AtomicFile.ReadAllText(path));
        await held;
    }

    [Fact]
    public async Task AFileBusyForTooLongGivesUpWithABusyError()
    {
        var path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, "hello");
        var held = Hold(path, 1000);
        var error = Assert.ThrowsAny<IOException>(() => AtomicFile.ReadAllText(path, ShortWait));
        Assert.True(AtomicFile.IsBusy(error));
        await held;
    }

    [Fact]
    public void AWriteKeepsTheOldFileAsBackupAndLeavesNoTemporaryFile()
    {
        var path = Path.Combine(_dir, "a.json");
        AtomicFile.WriteAllText(path, "one", path + ".bak");
        AtomicFile.WriteAllText(path, "two", path + ".bak");
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Equal("one", File.ReadAllText(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
    }

    // ── Settings ──

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    [Fact]
    public void NullSectionsInSettingsGetTheirDefaults()
    {
        File.WriteAllText(SettingsPath, """{ "schemaVersion": 1, "language": null, "general": null, "privacy": null, "appearance": { "bodyColor": null } }""");
        var store = new SettingsStore(_dir);
        var s = store.Load();
        Assert.Equal("system", s.Language);
        Assert.True(s.Privacy.MaskPersonalData);
        Assert.True(s.General.CloseToTray);
        Assert.Equal("graphite", s.Appearance.BodyColor);
        Assert.Equal(SettingsProblem.None, store.Problem);
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "language": "uk", "language": "en" }""")]
    [InlineData("""{ "schemaVersion": "1" }""")]
    [InlineData("""{ "schemaVersion": 1, "general": { "closeToTray": "yes" } }""")]
    [InlineData("""[]""")]
    [InlineData("")]
    [InlineData("{{{")]
    public void ABrokenSettingsFileIsKeptAsACopyAndTheBackupIsUsed(string broken)
    {
        var store = new SettingsStore(_dir);
        store.Save(new AppSettings { Language = "uk" });
        store.Save(new AppSettings { Language = "uk", Sound = new SoundSettings { SpeakerVolume = 33 } });
        File.WriteAllText(SettingsPath, broken);

        var again = new SettingsStore(_dir);
        var s = again.Load();
        Assert.Equal(SettingsProblem.Corrupt, again.Problem);
        Assert.Equal(1, again.RestoredBackup);
        Assert.Equal("uk", s.Language);
        Assert.Equal(broken, File.ReadAllText(again.CorruptCopy!));
        Assert.False(again.ReadOnly);
    }

    [Fact]
    public async Task ABusySettingsFileIsReadAgainNotTakenForBroken()
    {
        new SettingsStore(_dir).Save(new AppSettings { Language = "uk" });
        var held = Hold(SettingsPath, 300);
        var store = new SettingsStore(_dir);
        Assert.Equal("uk", store.Load().Language);
        Assert.Equal(SettingsProblem.None, store.Problem);
        await held;
        Assert.Empty(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task ASettingsFileBusyTheWholeTimeIsLeftAloneAndSettingsStayInMemory()
    {
        var first = new SettingsStore(_dir);
        first.Save(new AppSettings { Language = "uk" });
        var before = File.ReadAllText(SettingsPath);
        var held = Hold(SettingsPath, 1500);

        var store = new SettingsStore(_dir, ShortWait);
        store.Load();
        Assert.Equal(SettingsProblem.Busy, store.Problem);
        Assert.True(store.ReadOnly);
        store.Save(store.Current with { Language = "en" });
        await held;

        Assert.Equal(before, File.ReadAllText(SettingsPath));
        Assert.Empty(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }

    // ── Profiles ──

    [Fact]
    public void NullsInAProfileGetTheirDefaults()
    {
        var p = ProfileJson.Parse("""
            { "schemaVersion": 1, "name": null, "haptics": null, "adaptiveTriggers": { "r2": { "mode": null, "values": null } },
              "macros": [ null, { "id": "m", "steps": [ null ] } ], "buttons": { "Cross": null }, "tags": [ null ],
              "games": [ null, "" ], "lighting": { "colors": null, "scene": null }, "gyro": { "button": null },
              "touchpad": { "zones": { "Left": null } } }
            """);
        Assert.Equal("", p.Name);
        Assert.NotNull(p.Haptics);
        Assert.Equal("off", p.AdaptiveTriggers.R2!.Mode);
        Assert.Empty(p.AdaptiveTriggers.R2.Values);
        Assert.Empty(Assert.Single(p.Macros).Steps);
        Assert.Empty(p.Buttons);
        Assert.Empty(p.Tags);
        Assert.Empty(p.Games);
        Assert.NotEmpty(p.Lighting.Colors);
        Assert.NotNull(p.Lighting.Scene);
        Assert.NotNull(p.Gyro.Button);
        Assert.Empty(p.Touchpad.Zones);

        var noTriggers = ProfileJson.Parse("""{ "schemaVersion": 1, "adaptiveTriggers": null }""");
        Assert.NotNull(noTriggers.AdaptiveTriggers);
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "name": "a", "name": "b" }""")]
    [InlineData("""{ "schemaVersion": "1" }""")]
    [InlineData("""{ "schemaVersion": 1, "emulation": "Hovercraft" }""")]
    [InlineData("""{ "schemaVersion": 1, "macros": { } }""")]
    [InlineData("""[]""")]
    [InlineData("")]
    [InlineData("null")]
    public void ABrokenProfileOnlyFailsAsInvalidData(string broken) =>
        Assert.Throws<InvalidDataException>(() => ProfileJson.Parse(broken));

    [Fact]
    public void AProfileFromANewerVersionSaysSo()
    {
        var error = Assert.Throws<InvalidDataException>(() => ProfileJson.Parse("""{ "schemaVersion": 99 }"""));
        Assert.IsType<NewerSchemaException>(error.InnerException);
    }

    [Fact]
    public void UnreadableProfilesAreListedAndLeftAsTheyAre()
    {
        var store = new ProfileStore(Path.Combine(_dir, "profiles"));
        store.Save("good", new Profile { Name = "Good" });
        File.WriteAllText(store.PathOf("broken"), "{{{");
        var all = store.LoadAll();
        Assert.Equal(["good"], all.Select(p => p.Id));
        Assert.Equal(["broken"], store.Unreadable);
        Assert.Equal("{{{", File.ReadAllText(store.PathOf("broken")));
    }

    [Fact]
    public async Task ABusyProfileIsReadOnceFree()
    {
        var store = new ProfileStore(Path.Combine(_dir, "profiles"));
        store.Save("good", new Profile { Name = "Good" });
        var held = Hold(store.PathOf("good"), 300);
        Assert.True(store.TryLoad("good", out var p));
        Assert.Equal("Good", p.Name);
        await held;
    }

    // ── Journal ──

    private string JournalPath => Path.Combine(_dir, "journal.json");

    private sealed class Handler(string kind, bool safePart = false) : IRollbackHandler, IRecoveredRollback
    {
        public List<string> Reverted { get; } = [];
        public List<string> SafeParts { get; } = [];
        public string Kind { get; } = kind;

        public bool Revert(JournalEntry entry)
        {
            Reverted.Add(entry.Data);
            return true;
        }

        public string? RevertSafePart(JournalEntry entry)
        {
            if (!safePart) return entry.Data;
            SafeParts.Add(entry.Data);
            return "rest of " + entry.Data;
        }
    }

    [Fact]
    public void EntriesNameTheProcessThatOwnsThem()
    {
        using var j = new SystemJournal(JournalPath);
        j.Record("k", "d");
        var e = Assert.Single(j.Entries);
        Assert.Equal(Environment.ProcessId, e.OwnerPid);
        Assert.Equal(SystemJournal.CurrentProcess.StartUtc, e.OwnerStartUtc);
    }

    [Fact]
    public void ARunningOwnerKeepsItsEntriesAGoneOneLosesThem()
    {
        var other = (Pid: 424242, StartUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        using (var owner = new SystemJournal(JournalPath, new JournalOptions { Owner = other })) owner.Record("k", "theirs");

        var handler = new Handler("k");
        var alive = true;
        using var j = new SystemJournal(JournalPath, new JournalOptions { IsAlive = (pid, start) => alive && pid == other.Pid && start == other.StartUtc });
        j.RegisterHandler(handler);
        Assert.Equal((0, 1), j.RevertAll("test"));
        Assert.Empty(handler.Reverted);

        alive = false;
        Assert.Equal((1, 0), j.RevertAll("test"));
        Assert.Equal(["theirs"], handler.Reverted);
    }

    [Fact]
    public void EntriesWithoutAnOwnerBelongToARunningOldHost()
    {
        var root = TestSupport.CopyPreview3Files();
        try
        {
            var path = Path.Combine(root, "data", "journal.json");
            using var j = new SystemJournal(path, new JournalOptions { LegacyOwnerAlive = () => true });
            j.RegisterHandler(new Handler("hidhide"));
            j.RegisterHandler(new Handler("mic-mute"));
            Assert.Equal((0, 2), j.RevertAll("test"));
            Assert.Equal(2, j.Entries.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ADamagedJournalIsReadBackFromItsBackupAndOnlyTheSafePartIsUndone()
    {
        using (var writer = new SystemJournal(JournalPath))
        {
            writer.Record("hidhide", "pad");
            writer.Record("mic-mute", "mic");
        }
        File.WriteAllText(JournalPath, "{\"half a fil");

        var hidHide = new Handler("hidhide", safePart: true);
        var mic = new Handler("mic-mute");
        using var j = new SystemJournal(JournalPath);
        j.RegisterHandler(hidHide);
        j.RegisterHandler(mic);

        var entry = Assert.Single(j.Entries); // the backup holds the journal before the last write
        Assert.True(j.Damaged);
        Assert.True(entry.Recovered);
        Assert.Single(Directory.GetFiles(_dir, "journal.json.corrupt-*"));

        j.RevertAll("start");
        Assert.Equal(["pad"], hidHide.SafeParts);
        Assert.Empty(hidHide.Reverted);
        Assert.Equal("rest of pad", Assert.Single(j.RecoveredEntries).Data);

        Assert.Equal((1, 0), j.RevertRecovered());
        Assert.Equal(["rest of pad"], hidHide.Reverted);
        Assert.Empty(j.Entries);
    }

    [Fact]
    public void RecoveredEntriesWithNoSafePartWaitForTheUser()
    {
        using (var writer = new SystemJournal(JournalPath))
        {
            writer.Record("mic-mute", "mic");
            writer.Record("mic-mute", "mic 2");
        }
        File.WriteAllText(JournalPath, "garbage");
        var mic = new Handler("mic-mute");
        using var j = new SystemJournal(JournalPath);
        j.RegisterHandler(mic);
        j.RevertAll("start");
        Assert.Empty(mic.Reverted);
        Assert.Single(j.RecoveredEntries);

        j.DiscardRecovered();
        Assert.Empty(mic.Reverted);
        Assert.Empty(j.Entries);
    }

    [Fact]
    public void AWriteCutOffBeforeTheSwapIsTakenFromItsTemporaryFile()
    {
        using (var writer = new SystemJournal(JournalPath)) writer.Record("k", "d");
        File.Move(JournalPath, JournalPath + ".tmp"); // power cut between the two renames of a replace
        using var j = new SystemJournal(JournalPath);
        Assert.Single(j.Entries);
        Assert.True(File.Exists(JournalPath));
    }

    [Fact]
    public void WithoutTheJournalFileAnOldBackupBringsNothingBack()
    {
        File.WriteAllText(JournalPath + ".bak", """[{ "id": "x", "kind": "k", "data": "d", "createdUtc": "2026-12-01T00:00:00Z" }]""");
        using var j = new SystemJournal(JournalPath);
        Assert.Empty(j.Entries);
        Assert.False(File.Exists(JournalPath + ".bak"));
    }

    [Fact]
    public async Task ABusyJournalNeverThrowsButRefusesNewChanges()
    {
        using (var writer = new SystemJournal(JournalPath)) writer.Record("k", "d");
        var held = Hold(JournalPath, 1500);
        using var j = new SystemJournal(JournalPath, new JournalOptions { BusyWait = ShortWait });
        j.RegisterHandler(new Handler("k"));
        Assert.Empty(j.Entries);
        Assert.Equal((0, 1), j.RevertAll("test"));
        Assert.False(j.Revert("whatever"));
        Assert.ThrowsAny<IOException>(() => j.Record("k", "new"));
        await held;
        Assert.Single(j.Entries);
    }

    [Fact]
    public void TwoProcessesWritingTheJournalLoseNothing()
    {
        using var a = new SystemJournal(JournalPath);
        using var b = new SystemJournal(JournalPath);
        Parallel.For(0, 60, i => (i % 2 == 0 ? a : b).Record("k", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(60, a.Entries.Count);
    }
}

/// <summary>Starting with Windows, against a fake registry: the real one is never touched by tests.</summary>
public sealed class AutostartTests
{
    private sealed class FakeEntries : IStartEntries
    {
        public Dictionary<string, string> Run { get; } = [];
        public Dictionary<string, byte[]> Approved { get; } = [];
        public string? RunValue(string name) => Run.GetValueOrDefault(name);
        public void SetRunValue(string name, string? value)
        {
            if (value is null) Run.Remove(name);
            else Run[name] = value;
        }
        public byte[]? ApprovedValue(string name) => Approved.GetValueOrDefault(name);
    }

    [Fact]
    public void OffByDefaultAndStartsTheBackgroundProcessQuoted()
    {
        var entries = new FakeEntries();
        var autostart = new Autostart(entries, @"C:\Apps\Sense Bridge\SenseBridge.Host.exe");
        Assert.Equal(AutostartState.Off, autostart.State);
        autostart.Set(true);
        Assert.Equal(@"""C:\Apps\Sense Bridge\SenseBridge.Host.exe""", entries.Run[Autostart.ValueName]);
        Assert.Equal(AutostartState.On, autostart.State);
        autostart.Set(false);
        Assert.Equal(AutostartState.Off, autostart.State);
    }

    [Fact]
    public void TaskManagersChoiceIsShownAndKept()
    {
        var entries = new FakeEntries();
        var autostart = new Autostart(entries, @"C:\SB\SenseBridge.Host.exe");
        autostart.Set(true);
        entries.Approved[Autostart.ValueName] = [3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal(AutostartState.DisabledInTaskManager, autostart.State);
        entries.Approved[Autostart.ValueName] = [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal(AutostartState.On, autostart.State);
    }

    [Fact]
    public void AnEntryForAnotherFolderIsNotThisCopysAndTurningOnPointsItHere()
    {
        // The folder was moved, or another copy registered itself: Windows would not start this one.
        var entries = new FakeEntries();
        entries.Run[Autostart.ValueName] = @"""D:\Old place\SenseBridge.Host.exe""";
        var autostart = new Autostart(entries, @"C:\SB\SenseBridge.Host.exe");
        Assert.Equal(AutostartState.Off, autostart.State);
        autostart.Set(true);
        Assert.Equal(@"""C:\SB\SenseBridge.Host.exe""", entries.Run[Autostart.ValueName]);
        Assert.Equal(AutostartState.On, new Autostart(entries, @"c:\sb\SenseBridge.Host.exe").State);
    }
}

/// <summary>Settings → Backup: one file with every setting and profile, restored safely.</summary>
public sealed class SettingsBackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-backup-" + Guid.NewGuid().ToString("N"));

    public SettingsBackupTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private (SettingsStore Settings, ProfileStore Profiles) Setup(string name)
    {
        var settings = new SettingsStore(Path.Combine(_dir, name));
        settings.Load();
        return (settings, new ProfileStore(settings.ProfilesDirectory));
    }

    [Fact]
    public void ABackupComesBackWithRiskyProfilesUnconfirmed()
    {
        var (settings, profiles) = Setup("a");
        settings.Update(s => s with { Language = "uk", Window = new WindowSettings { Left = 10, Right = 900, Bottom = 700 } });
        profiles.Save("default", new Profile());
        profiles.Save("p-keys", new Profile { Name = "Keys", Buttons = { ["Cross"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["Space"] } } });
        var zip = Path.Combine(_dir, "backup.zip");
        SettingsBackup.Create(zip, settings.Current, profiles.LoadAll());

        var (other, otherProfiles) = Setup("b");
        otherProfiles.Save("p-old", new Profile { Name = "Only here" });
        var content = SettingsBackup.Read(zip);
        Assert.Null(content.Settings.Window); // a window place belongs to its own PC's screens
        var waiting = SettingsBackup.Restore(content, other, otherProfiles, Path.Combine(_dir, "b", "backups", "before.zip"));

        Assert.Equal(1, waiting);
        Assert.Equal("uk", other.Current.Language);
        Assert.True(otherProfiles.TryLoad("p-keys", out var keys) && keys.Unconfirmed);
        Assert.False(otherProfiles.Exists("p-old"));
        Assert.True(File.Exists(Path.Combine(_dir, "b", "backups", "before.zip"))); // the replaced setup is kept
    }

    [Fact]
    public void AnythingElseIsRefused()
    {
        var notZip = Path.Combine(_dir, "x.zip");
        File.WriteAllText(notZip, "not a zip");
        Assert.Throws<InvalidDataException>(() => SettingsBackup.Read(notZip));

        var noSettings = Path.Combine(_dir, "y.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(noSettings, System.IO.Compression.ZipArchiveMode.Create)) zip.CreateEntry("profiles/p-a.json");
        Assert.Throws<InvalidDataException>(() => SettingsBackup.Read(noSettings));

        var badId = Path.Combine(_dir, "z.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(badId, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("settings.json").Open())) w.Write("{}");
            using (var w = new StreamWriter(zip.CreateEntry("profiles/../evil.json").Open())) w.Write("{}");
        }
        Assert.Throws<InvalidDataException>(() => SettingsBackup.Read(badId));
    }
}

public sealed class BackupSizeTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "sb-bomb-" + Guid.NewGuid().ToString("N") + ".zip");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void AnEntryIsUnpackedOnlyUpToItsDeclaredSize()
    {
        using (var zip = System.IO.Compression.ZipFile.Open(_path, System.IO.Compression.ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry(SenseBridge.Settings.SettingsBackup.SettingsEntry).Open()))
            writer.Write("{\"x\":\"" + new string('a', 3 * 1024 * 1024) + "\"}");
        // The headers now claim 1000 bytes: the local header (size at 22) and the central directory (size at 24).
        var bytes = File.ReadAllBytes(_path);
        for (var i = 0; i + 4 <= bytes.Length; i++)
        {
            var signature = BitConverter.ToUInt32(bytes, i);
            if (signature == 0x04034b50) BitConverter.TryWriteBytes(bytes.AsSpan(i + 22, 4), 1000u);
            else if (signature == 0x02014b50) BitConverter.TryWriteBytes(bytes.AsSpan(i + 24, 4), 1000u);
        }
        File.WriteAllBytes(_path, bytes);
        // .NET stops unpacking at the declared size, so the size limits checked from the headers hold.
        Assert.Throws<InvalidDataException>(() => SenseBridge.Settings.SettingsBackup.Read(_path));
    }
}
