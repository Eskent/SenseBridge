using System.Text.Json.Nodes;
using SenseBridge.Lighting;
using SenseBridge.Profiles;
using SenseBridge.Settings;
using SenseBridge.Virtual;

namespace SenseBridge.Tests;

/// <summary>Profile files (SPEC §6, §10.7): format, migrations, atomic store, default profile, auto-profile matching.</summary>
public sealed class ProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-profiles-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private ProfileStore Store() => new(Path.Combine(_dir, "profiles"));

    [Fact]
    public void AProfileSurvivesSaveAndLoad()
    {
        var store = Store();
        var profile = new Profile
        {
            Name = "No More Heroes",
            Tags = ["action"],
            Games = [@"D:\Games\NMH", "nmh.exe"],
            Emulation = EmulationMode.Xbox360,
            Lighting = new LightingSettings { Effect = LightEffect.Aurora, Colors = ["#00FFC8"] },
            Buttons = { ["Cross"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "Circle" } },
            LeftStick = new StickMapping { DeadZone = 0.1, Curve = 1.6, Output = StickOutput.Mouse },
            RightTrigger = new TriggerMapping { DeadZone = 0.05 },
        };

        store.Save("p-1", profile);
        Assert.True(Store().TryLoad("p-1", out var loaded));

        Assert.Equal(ProfileJson.Write(profile), ProfileJson.Write(loaded));
        var text = File.ReadAllText(store.PathOf("p-1"));
        Assert.Contains("\"emulation\": \"Xbox360\"", text, StringComparison.Ordinal);
        Assert.Contains("\"action\": \"Gamepad\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"profile\": null", text, StringComparison.Ordinal); // nulls stay out of the file
    }

    [Fact]
    public void NamesStayReadableInTheFile()
    {
        var store = Store();
        store.Save("p-uk", new Profile { Name = "Гонки" });
        Assert.Contains("\"name\": \"Гонки\"", File.ReadAllText(store.PathOf("p-uk")), StringComparison.Ordinal);
    }

    [Fact]
    public void AMinimalHandWrittenFileLoads()
    {
        var store = Store();
        File.WriteAllText(store.PathOf("hand"), """{ "name": "Mine", "buttons": { "R1": { "action": "Keys", "keys": [ "Space" ] } }, "lighting": null }""");

        Assert.True(store.TryLoad("hand", out var p));
        Assert.Equal("Mine", p.Name);
        Assert.NotNull(p.Lighting);
        Assert.Equal(["Space"], p.Buttons["R1"].Keys!);
        Assert.Equal(Profile.CurrentSchemaVersion, p.SchemaVersion);
    }

    [Fact]
    public void ANewerSchemaIsRefusedNotMisread()
    {
        var doc = new JsonObject { ["schemaVersion"] = Profile.CurrentSchemaVersion + 1 };
        Assert.Throws<InvalidDataException>(() => ProfileMigrations.Upgrade(doc));

        var store = Store();
        File.WriteAllText(store.PathOf("future"), doc.ToJsonString());
        Assert.False(store.TryLoad("future", out _));
        Assert.True(File.Exists(store.PathOf("future"))); // never deleted
    }

    [Fact]
    public void LoadAllSkipsBrokenFilesAndPutsTheDefaultFirst()
    {
        var store = Store();
        store.Save("p-b", new Profile { Name = "B" });
        store.Save(Profile.DefaultId, new Profile());
        store.Save("p-a", new Profile { Name = "A" });
        File.WriteAllText(store.PathOf("broken"), "{ not json");
        File.WriteAllText(Path.Combine(store.Directory, "Not An Id.json"), "{}");

        var all = store.LoadAll();

        Assert.Equal([Profile.DefaultId, "p-a", "p-b"], all.Select(p => p.Id));
    }

    [Fact]
    public void TheDefaultProfileStartsWithTheOldLightingOnce()
    {
        var store = Store();
        store.EnsureDefault(new LightingSettings { Scene = "aurora", Effect = LightEffect.Aurora });
        store.EnsureDefault(new LightingSettings { Scene = "lava" }); // already there: unchanged

        Assert.True(store.TryLoad(Profile.DefaultId, out var p));
        Assert.Equal("aurora", p.Lighting.Scene);
        Assert.False(store.Delete(Profile.DefaultId));
    }

    [Fact]
    public void ImportGetsANewIdAndExportWritesTheFile()
    {
        var store = Store();
        store.Save("p-x", new Profile { Name = "X", Emulation = EmulationMode.DualShock4 });
        var file = Path.Combine(_dir, "shared.json");
        store.Export("p-x", file);

        var id = store.Import(file);

        Assert.NotEqual("p-x", id);
        Assert.True(ProfileStore.IsValidId(id));
        Assert.True(store.TryLoad(id, out var imported));
        Assert.Equal(EmulationMode.DualShock4, imported.Emulation);
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("p-1a2b3c4d", true)]
    [InlineData("", false)]
    [InlineData("Upper", false)]
    [InlineData("../evil", false)]
    [InlineData("a b", false)]
    public void IdsAreSafeFileNames(string id, bool valid) => Assert.Equal(valid, ProfileStore.IsValidId(id));

    [Fact]
    public void StateRemembersTheChoiceAndLastUse()
    {
        var store = Store();
        var at = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        store.SaveState(new ProfileState { Active = "p-1", LastUsed = { ["p-1"] = at } });

        var state = store.LoadState();

        Assert.Equal("p-1", state.Active);
        Assert.Equal(at, state.LastUsed["p-1"]);
        Assert.False(File.Exists(store.PathOf("profiles-state"))); // beside the folder, never taken for a profile
    }

    [Fact]
    public void ACopyIsIndependent()
    {
        var p = new Profile { Games = ["a.exe"] };
        var copy = p.Copy();
        copy.Games.Add("b.exe");
        Assert.Single(p.Games);
    }

    // ── Auto-profile ───────────────────────────────────────────────────────

    private static (string, Profile) P(string id, params string[] games) => (id, new Profile { Games = [.. games] });

    [Fact]
    public void AGameMatchesByNameFolderOrPath()
    {
        var profiles = new[]
        {
            P("byname", "game.exe"),
            P("folder", @"D:\Games\Studio"),
            P("deeper", @"D:\Games\Studio\Game"),
            P("exact", @"D:\Games\Other\launcher.exe"),
        };

        Assert.Equal("deeper", GameMatch.Find(profiles, @"D:\Games\Studio\Game\bin\game.exe"));
        Assert.Equal("folder", GameMatch.Find(profiles, @"D:\Games\Studio\Tool\tool.exe"));
        Assert.Equal("exact", GameMatch.Find(profiles, @"d:\games\other\LAUNCHER.EXE"));
        Assert.Equal("byname", GameMatch.Find(profiles, @"C:\Elsewhere\GAME.exe"));
        Assert.Null(GameMatch.Find(profiles, @"D:\Games\Studios\x.exe")); // a folder must match whole names
        Assert.Null(GameMatch.Find(profiles, null));
    }

    // ── Installed games ────────────────────────────────────────────────────

    [Fact]
    public void SteamFilesAreRead()
    {
        const string libraries = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"C:\\Program Files (x86)\\Steam"
                    "apps" { "228980" "1" }
                }
                // a comment
                "1" { "path" "E:\\SteamLibrary" }
            }
            """;
        Assert.Equal([@"C:\Program Files (x86)\Steam", @"E:\SteamLibrary"], Vdf.Values(libraries, "path"));

        const string manifest = """
            "AppState"
            {
                "appid"		"12345"
                "name"		"No More \"Heroes\""
                "installdir"		"NMH"
            }
            """;
        Assert.Equal("12345", Vdf.Values(manifest, "appid").Single());
        Assert.Equal("No More \"Heroes\"", Vdf.Values(manifest, "name").Single());
        Assert.Equal("NMH", Vdf.Values(manifest, "installdir").Single());
    }
}
