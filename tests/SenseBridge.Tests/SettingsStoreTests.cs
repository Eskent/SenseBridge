using System.Text.Json.Nodes;
using SenseBridge.Settings;

namespace SenseBridge.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void MissingFileGivesDefaults()
    {
        var s = new SettingsStore(_dir).Load();
        Assert.True(s.Privacy.MaskPersonalData);
        Assert.False(s.Updates.CheckForUpdates);
        Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
    }

    [Fact]
    public void SaveThenLoadRoundTrips()
    {
        var store = new SettingsStore(_dir);
        store.Save(new AppSettings { Language = "uk", Developer = new DeveloperSettings { PerformanceOverlay = true } });
        var loaded = new SettingsStore(_dir).Load();
        Assert.Equal("uk", loaded.Language);
        Assert.True(loaded.Developer.PerformanceOverlay);
        Assert.Contains("\"schemaVersion\": 1", File.ReadAllText(store.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsFiveRollingBackups()
    {
        var store = new SettingsStore(_dir);
        for (var i = 0; i < 8; i++) store.Save(new AppSettings { Language = $"l{i}" });
        for (var n = 1; n <= SettingsStore.BackupCount; n++) Assert.True(File.Exists(store.BackupPath(n)));
        Assert.False(File.Exists(store.BackupPath(SettingsStore.BackupCount + 1)));
        Assert.Contains("\"l6\"", File.ReadAllText(store.BackupPath(1)), StringComparison.Ordinal);
        Assert.False(File.Exists(store.FilePath + ".tmp"));
    }

    [Fact]
    public void CorruptFileRecoversFromNewestBackup()
    {
        var store = new SettingsStore(_dir);
        store.Save(new AppSettings { Language = "en" });
        store.Save(new AppSettings { Language = "uk" });
        File.WriteAllText(store.FilePath, "{ this is not json");

        var loaded = new SettingsStore(_dir).Load();
        Assert.Equal("en", loaded.Language); // .bak1 holds the previous good file
        Assert.Single(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }

    [Fact]
    public void CorruptFileWithoutBackupsGivesDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "[]");
        var loaded = new SettingsStore(_dir).Load();
        Assert.Equal("system", loaded.Language);
    }

    [Fact]
    public void FileWithoutSchemaVersionIsMigrated()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{ "language": "uk" }""");
        var loaded = new SettingsStore(_dir).Load();
        Assert.Equal("uk", loaded.Language);
        Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
    }

    [Fact]
    public void SectionsMissingFromOlderFilesGetDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{ "schemaVersion": 1, "privacy": { "maskPersonalData": false } }""");
        var loaded = new SettingsStore(_dir).Load();
        Assert.NotNull(loaded.General);
        Assert.True(loaded.General.CloseToTray);
        Assert.NotNull(loaded.Appearance);
        Assert.Equal("graphite", loaded.Appearance.BodyColor);
        Assert.NotNull(loaded.Developer);
        Assert.False(loaded.Privacy.MaskPersonalData);
    }

    [Fact]
    public void MigrationStepsRunInOrder()
    {
        var doc = new JsonObject { ["schemaVersion"] = 0 };
        var calls = new List<int>();
        SettingsMigrations.Upgrade(doc, new Dictionary<int, Action<JsonObject>> { [0] = _ => calls.Add(0) });
        Assert.Equal([0], calls);
        Assert.Equal(AppSettings.CurrentSchemaVersion, doc["schemaVersion"]!.GetValue<int>());
    }

    [Fact]
    public void NewerSchemaIsRejectedNotOverwritten()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{ "schemaVersion": 999 }""");
        new SettingsStore(_dir).Load();
        Assert.Single(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }

    /// <summary>Lighting moved into profiles (Phase 4): old files still load it, new ones leave it out.</summary>
    [Fact]
    public void LegacyLightingLoadsAndIsDroppedOnSave()
    {
        var settings = new SettingsStore(_dir);
        File.WriteAllText(settings.FilePath, """{ "schemaVersion": 1, "lighting": { "scene": "candle" } }""");
        Assert.Equal("candle", settings.Load().Lighting?.Scene);

        settings.Update(s => s with { Lighting = null });
        Assert.DoesNotContain("lighting", File.ReadAllText(settings.FilePath), StringComparison.Ordinal);
        Assert.Null(new SettingsStore(_dir).Load().Lighting);
    }
}
