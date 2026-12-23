using System.Windows.Threading;
using SenseBridge.App.Localization;
using SenseBridge.Profiles;
using SenseBridge.Settings;

namespace SenseBridge.App.Services;

/// <summary>A profile file and its id.</summary>
public sealed record ProfileInfo(string Id, Profile Profile)
{
    public bool IsDefault => Id == Profile.DefaultId;

    /// <summary>The user's name, or the localized name of the default profile.</summary>
    public string Name => ProfileLibrary.NameOf(Id, Profile);
}

/// <summary>
/// The window's side of profiles (SPEC §10.7): it reads and writes the profile files, and the host runs them. Every
/// save tells the host to reload; the host says which profile is active (its own choice while a game runs). UI thread.
/// </summary>
public sealed class ProfileLibrary
{
    private readonly HostClient _host;
    private List<ProfileInfo> _all = [];

    public ProfileLibrary(HostClient host, SettingsStore settings)
    {
        _host = host;
        Store = new ProfileStore(settings.ProfilesDirectory);
        Store.EnsureDefault(settings.Current.Lighting);
        // Lighting lived in settings.json before profiles. The window moves it into the default profile, also when the
        // host created that file first, or an older SenseBridge wrote settings since: settings then hold the newest.
        if (settings.Current.Lighting is { } legacy)
        {
            if (Store.TryLoad(Profile.DefaultId, out var main))
            {
                main.Lighting = legacy;
                Store.Save(Profile.DefaultId, main);
            }
            settings.Update(s => s with { Lighting = null });
            host.ReloadProfiles();
        }
        var dispatcher = Dispatcher.CurrentDispatcher;
        host.ProfileChanged += () => dispatcher.BeginInvoke(() => Changed?.Invoke());
        host.ProfilesEdited += () => dispatcher.BeginInvoke(() =>
        {
            Reload();
            Changed?.Invoke();
        });
        Reload();
    }

    public ProfileStore Store { get; }

    /// <summary>Profiles were saved, created or deleted here, or the host switched to another one.</summary>
    public event Action? Changed;

    public IReadOnlyList<ProfileInfo> All => _all;

    /// <summary>The profile the user chose (header, controller button).</summary>
    public string BaseId => _host.Profile.Base;

    /// <summary>The profile running now: a game's while it runs, otherwise the chosen one.</summary>
    public string ActiveId => Exists(_host.Profile.Active) ? _host.Profile.Active : Profile.DefaultId;

    /// <summary>The exe that made the active profile run, or null when it was chosen.</summary>
    public string? Game => _host.Profile.Game;

    public ProfileInfo Active => Get(ActiveId);

    public static string NameOf(string id, Profile profile) =>
        !string.IsNullOrWhiteSpace(profile.Name) ? profile.Name.Trim() : id == Profile.DefaultId ? Loc.T("Profiles.DefaultName") : id;

    public bool Exists(string id) => _all.Any(p => p.Id == id);

    public ProfileInfo Get(string id) => _all.FirstOrDefault(p => p.Id == id) ?? _all[0];

    /// <summary>When each profile was last active (the host keeps this).</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> LastUsed => Store.LoadState().LastUsed;

    public void Reload()
    {
        var all = Store.LoadAll().Select(p => new ProfileInfo(p.Id, p.Profile)).ToList();
        if (!all.Any(p => p.IsDefault)) all.Insert(0, new ProfileInfo(Profile.DefaultId, new Profile()));
        _all = all;
    }

    /// <summary>Saves and has the host pick up the change. <paramref name="retryEmulation"/>: see <see cref="HostClient.ReloadProfiles"/>.</summary>
    public void Save(string id, Profile profile, bool retryEmulation = false)
    {
        Store.Save(id, profile);
        Reload();
        _host.ReloadProfiles(retryEmulation);
        Changed?.Invoke();
    }

    /// <summary>Changes a copy of a profile and saves it.</summary>
    public void Edit(string id, Action<Profile> change, bool retryEmulation = false)
    {
        var copy = Get(id).Profile.Copy();
        change(copy);
        Save(id, copy, retryEmulation);
    }

    public string Create(Profile profile)
    {
        var id = Store.NewId();
        Save(id, profile);
        return id;
    }

    public void Delete(string id)
    {
        if (!Store.Delete(id)) return;
        Reload();
        _host.ReloadProfiles();
        Changed?.Invoke();
    }

    /// <summary>Imports a profile file. It stays unconfirmed when it presses keys, uses the mouse or switches with games.</summary>
    public string Import(string path)
    {
        var id = Store.Import(path);
        try
        {
            // Nothing in it acts outside games: there is nothing to confirm.
            if (Store.TryLoad(id, out var imported) && ProfileSafety.Actions(imported).Count == 0)
            {
                imported.Unconfirmed = false;
                Store.Save(id, imported);
            }
        }
        catch
        {
            // Half imported: leave no file behind that the window could not show properly.
            Store.Delete(id);
            throw;
        }
        Reload();
        _host.ReloadProfiles();
        Changed?.Invoke();
        return id;
    }

    /// <summary>Makes a profile the user's choice; the host answers with the switch.</summary>
    public void Choose(string id) => _host.SetProfile(id);
}
