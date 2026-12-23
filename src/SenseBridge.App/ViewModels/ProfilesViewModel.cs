using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Lighting;
using SenseBridge.Profiles;
using SenseBridge.Virtual;

namespace SenseBridge.App.ViewModels;

/// <summary>A profile on the Profiles page.</summary>
public sealed partial class ProfileCard : LocalizedObject
{
    public ProfileCard(ProfileInfo info, bool chosen, bool running, string? game, DateTimeOffset? lastUsed)
    {
        Info = info;
        IsChosen = chosen;
        IsRunning = running;
        Game = game;
        LastUsed = lastUsed;
        var p = info.Profile.Lighting.ToParams();
        var c = p.ColorCount > 0 ? p.Colors[0] : new Theming.Rgb(0x1F, 0x4B, 0xFF);
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(c.R, c.G, c.B));
        brush.Freeze();
        LightBrush = brush;
    }

    public ProfileInfo Info { get; }
    public string Id => Info.Id;
    public string Name => Info.Name;
    public bool IsDefault => Info.IsDefault;
    public bool IsChosen { get; }
    public bool IsRunning { get; }
    public string? Game { get; }
    public DateTimeOffset? LastUsed { get; }

    /// <summary>The lighting's main colour.</summary>
    public Brush LightBrush { get; }

    public IReadOnlyList<string> Tags => Info.Profile.Tags;

    [ObservableProperty] private bool _isSelected;

    /// <summary>"Not confirmed", "Running for game.exe" or "Chosen", or null.</summary>
    public string? Badge => Info.Profile.Unconfirmed ? Loc.T("Profiles.Unconfirmed.Badge")
        : IsRunning && Game is not null && !IsChosen ? Loc.F("Profiles.RunningFor", Game)
        : IsChosen ? Loc.T("Profiles.Chosen") : null;

    /// <summary>How games see the controller · changes · games.</summary>
    public string Details
    {
        get
        {
            var p = Info.Profile;
            var changes = p.Buttons.Count + (p.LeftStick == new StickMapping() ? 0 : 1) + (p.RightStick == new StickMapping() ? 0 : 1) +
                          (p.LeftTrigger == new TriggerMapping() ? 0 : 1) + (p.RightTrigger == new TriggerMapping() ? 0 : 1);
            var parts = new List<string> { Loc.T($"Emulation.Mode.{p.Emulation}") };
            parts.Add(changes == 0 ? Loc.T("Profiles.NoChanges") : Loc.F("Profiles.Changes", changes));
            if (p.Games.Count > 0) parts.Add(Loc.F("Profiles.Games", p.Games.Count));
            return string.Join(" · ", parts);
        }
    }

    public string LastUsedText
    {
        get
        {
            if (LastUsed is not { } at) return Loc.T("Profiles.NeverUsed");
            var local = at.ToLocalTime();
            var time = local.ToString("t", CultureInfo.CurrentCulture);
            var days = (DateTime.Today - local.Date).Days;
            return days switch
            {
                0 => Loc.F("Profiles.UsedToday", time),
                1 => Loc.F("Profiles.UsedYesterday", time),
                _ => Loc.F("Profiles.UsedOn", local.ToString("d", CultureInfo.CurrentCulture)),
            };
        }
    }
}

/// <summary>A game entry of the selected profile: an exe name, an exe path or a folder.</summary>
public sealed class GameEntry(string value)
{
    public string Value { get; } = value;
    public bool IsPath => Value.Contains('\\') || Value.Contains('/');
    public string Name => IsPath ? System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Value)) : Value;
    public string? Folder => IsPath ? Value : null;
}

/// <summary>A game found on this PC, for the picker.</summary>
public sealed class InstalledGameItem(InstalledGame game, string? profileName)
{
    public InstalledGame Game { get; } = game;
    public string Name => Game.Name;
    public string Store => Game.Store;
    public string Folder => Game.Folder;

    /// <summary>The profile that already has this game, if any.</summary>
    public string? ProfileName { get; } = profileName;
}

/// <summary>
/// The Profiles page (SPEC §8.5 item 6, §10.7): cards sorted by last use, search over names, tags and games, and an
/// editor for the selected one — name, tags, the games that switch to it, how games see the controller — plus new,
/// duplicate, import, export, reset and delete. Buttons and lighting are edited on their pages for the profile in use.
/// </summary>
public sealed partial class ProfilesViewModel : ObservableObject
{
    private readonly ProfileLibrary _profiles;
    private readonly DispatcherTimer _saveText = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _deleteTimeout = new() { Interval = TimeSpan.FromSeconds(4) };
    private IReadOnlyList<InstalledGame>? _scanned;
    private string? _editingId;
    private bool _syncing;

    public ProfilesViewModel(ShellViewModel shell, ProfileLibrary profiles)
    {
        Shell = shell;
        _profiles = profiles;
        Modes = [new(EmulationMode.Off), new(EmulationMode.Xbox360), new(EmulationMode.DualShock4), new(EmulationMode.DualSense)];
        _saveText.Tick += (_, _) => SaveText();
        _deleteTimeout.Tick += (_, _) =>
        {
            _deleteTimeout.Stop();
            ConfirmDelete = false;
        };
        profiles.Changed += Refresh;
        Loc.Changed += Refresh;
        Refresh();
    }

    public ShellViewModel Shell { get; }

    /// <summary>Asks the view for a file to open: (filter) → path or null.</summary>
    public Func<string, string?>? AskOpenPath { get; set; }

    /// <summary>Asks the view where to save: (file name, filter) → path or null.</summary>
    public Func<string, string, string?>? AskSavePath { get; set; }

    public IReadOnlyList<EmulationModeOption> Modes { get; }

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<ProfileCard> _cards = [];
    [ObservableProperty] private ProfileCard? _selected;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editTags = "";
    [ObservableProperty] private IReadOnlyList<GameEntry> _games = [];
    [ObservableProperty] private EmulationModeOption? _selectedMode;
    [ObservableProperty] private bool _confirmDelete;

    [ObservableProperty] private bool _showInstalled;
    [ObservableProperty] private bool _scanning;
    [ObservableProperty] private string _installedSearch = "";
    [ObservableProperty] private IReadOnlyList<InstalledGameItem> _installed = [];

    public bool HasSelection => Selected is not null;

    /// <summary>The selected profile was imported and its keys, mouse, macros and games are still off.</summary>
    public bool IsUnconfirmed => Selected is { Info.Profile.Unconfirmed: true };

    /// <summary>What the selected imported profile would do once confirmed, dangerous first.</summary>
    public IReadOnlyList<ProfileActionItem> UnconfirmedActions => Selected is { Info.Profile.Unconfirmed: true } card
        ? [.. ProfileSafety.Actions(card.Info.Profile).Select(ProfileActionItem.From)]
        : [];
    public bool CanDelete => Selected is { IsDefault: false };
    public bool CanUse => Selected is { IsChosen: false };
    public bool NoMatches => Cards.Count == 0;
    public bool NoInstalled => ShowInstalled && !Scanning && Installed.Count == 0;
    public string DeleteText => Loc.T(ConfirmDelete ? "Profiles.DeleteConfirm" : "Profiles.Delete");

    partial void OnSearchChanged(string value) => Refresh();

    partial void OnInstalledSearchChanged(string value) => FilterInstalled();

    partial void OnConfirmDeleteChanged(bool value) => OnPropertyChanged(nameof(DeleteText));

    partial void OnSelectedChanged(ProfileCard? value)
    {
        foreach (var c in Cards) c.IsSelected = ReferenceEquals(c, value);
        ConfirmDelete = false;
        if (_saveText.IsEnabled) SaveText();
        LoadEditor();
        foreach (var name in (string[])[nameof(HasSelection), nameof(CanDelete), nameof(CanUse), nameof(IsUnconfirmed), nameof(UnconfirmedActions)])
            OnPropertyChanged(name);
    }

    /// <summary>Cards from the files, sorted by last use; keeps the selection.</summary>
    private void Refresh()
    {
        var lastUsed = _profiles.LastUsed;
        var query = Search.Trim();
        var cards = _profiles.All
            .Select(p => new ProfileCard(p, p.Id == _profiles.BaseId, p.Id == _profiles.ActiveId, _profiles.Game,
                lastUsed.TryGetValue(p.Id, out var at) ? at : null))
            .Where(c => query.Length == 0 || Matches(c, query))
            .OrderByDescending(c => c.LastUsed ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var keep = Selected?.Id;
        Cards = cards;
        _syncing = true;
        Selected = cards.FirstOrDefault(c => c.Id == keep) ?? (keep is null ? cards.FirstOrDefault() : null);
        _syncing = false;
        foreach (var c in cards) c.IsSelected = ReferenceEquals(c, Selected);
        LoadEditor();
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(CanUse));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsUnconfirmed));
        OnPropertyChanged(nameof(UnconfirmedActions));
    }

    private static bool Matches(ProfileCard c, string query) =>
        c.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        c.Tags.Any(t => t.Contains(query, StringComparison.CurrentCultureIgnoreCase)) ||
        c.Info.Profile.Games.Any(g => g.Contains(query, StringComparison.OrdinalIgnoreCase));

    private void LoadEditor()
    {
        if (Selected is not { } card || _saveText.IsEnabled) return;
        _editingId = card.Id;
        _syncing = true;
        EditName = card.Info.Profile.Name.Length > 0 || !card.IsDefault ? card.Info.Profile.Name : card.Name;
        EditTags = string.Join(", ", card.Tags);
        Games = [.. card.Info.Profile.Games.Select(g => new GameEntry(g))];
        SelectedMode = Modes.FirstOrDefault(m => m.Mode == card.Info.Profile.Emulation);
        _syncing = false;
        MarkInstalled();
    }

    // ── Editing the selected profile ───────────────────────────────────────

    partial void OnEditNameChanged(string value) => TextChanged();

    partial void OnEditTagsChanged(string value) => TextChanged();

    private void TextChanged()
    {
        if (_syncing || Selected is null) return;
        _saveText.Stop();
        _saveText.Start();
    }

    /// <summary>Saves the name and tags typed for the profile they belong to (the selection may have moved on).</summary>
    private void SaveText()
    {
        _saveText.Stop();
        if (_editingId is not { } id || !_profiles.Exists(id)) return;
        var name = EditName.Trim();
        var tags = EditTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        _profiles.Edit(id, p =>
        {
            // The default profile keeps its localized name until the user really renames it.
            p.Name = id == Profile.DefaultId && name == ProfileLibrary.NameOf(id, new Profile()) ? "" : name;
            p.Tags = tags;
        });
    }

    partial void OnSelectedModeChanged(EmulationModeOption? value)
    {
        if (_syncing || value is null || Selected is not { } card || card.Info.Profile.Emulation == value.Mode) return;
        _profiles.Edit(card.Id, p => p.Emulation = value.Mode, retryEmulation: card.Id == _profiles.ActiveId);
    }

    [RelayCommand]
    private void AddExe()
    {
        if (Selected is not { } card || AskOpenPath?.Invoke(Loc.T("Profiles.ExeFilter")) is not { } path) return;
        AddGame(card.Id, path);
    }

    [RelayCommand]
    private void RemoveGame(GameEntry entry)
    {
        if (Selected is not { } card) return;
        _profiles.Edit(card.Id, p => p.Games.RemoveAll(g => string.Equals(g, entry.Value, StringComparison.OrdinalIgnoreCase)));
    }

    private void AddGame(string id, string entry) => _profiles.Edit(id, p =>
    {
        if (!p.Games.Contains(entry, StringComparer.OrdinalIgnoreCase)) p.Games.Add(entry);
    });

    // ── Profiles ───────────────────────────────────────────────────────────

    [RelayCommand]
    private void New() => Select(_profiles.Create(Starter(Loc.T("Profiles.NewName"))));

    /// <summary>
    /// New profiles take the default profile's lighting and emulation, so turning them on changes nothing you see;
    /// buttons start as they are.
    /// </summary>
    private Profile Starter(string name)
    {
        var main = _profiles.Get(Profile.DefaultId).Profile.Copy();
        return new Profile { Name = name, Lighting = main.Lighting, Emulation = main.Emulation };
    }

    [RelayCommand]
    private void Duplicate()
    {
        if (Selected is not { } card) return;
        var copy = card.Info.Profile.Copy();
        copy.Name = Loc.F("Profiles.CopyName", card.Name);
        copy.Games = []; // two profiles for one game would fight over it
        Select(_profiles.Create(copy));
    }

    [RelayCommand]
    private void Use()
    {
        if (Selected is { } card) _profiles.Choose(card.Id);
    }

    [RelayCommand]
    private void EditButtons()
    {
        if (Selected is not { } card) return;
        _profiles.Choose(card.Id);
        Shell.Navigate("mapping");
    }

    [RelayCommand]
    private void EditLighting()
    {
        if (Selected is not { } card) return;
        _profiles.Choose(card.Id);
        Shell.Navigate("lighting");
    }

    /// <summary>Back to how a new profile starts: name, tags and games stay.</summary>
    [RelayCommand]
    private void Reset()
    {
        if (Selected is not { } card) return;
        var keep = card.Info.Profile;
        var fresh = card.IsDefault ? new Profile() : Starter(keep.Name);
        fresh.Name = keep.Name;
        fresh.Tags = [.. keep.Tags];
        fresh.Games = [.. keep.Games];
        // The games came from the imported file: they still wait for "Turn them on".
        fresh.Unconfirmed = keep.Unconfirmed;
        _profiles.Save(card.Id, fresh, retryEmulation: false);
    }

    [RelayCommand]
    private void Delete()
    {
        if (Selected is not { IsDefault: false } card) return;
        if (!ConfirmDelete)
        {
            ConfirmDelete = true;
            _deleteTimeout.Start();
            return;
        }
        _deleteTimeout.Stop();
        ConfirmDelete = false;
        Selected = null;
        _profiles.Delete(card.Id);
    }

    [RelayCommand]
    private void Export()
    {
        if (Selected is not { } card) return;
        var file = string.Concat(card.Name.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)) + ".json";
        if (AskSavePath?.Invoke(file, Loc.T("Profiles.JsonFilter")) is not { } path) return;
        try
        {
            _profiles.Store.Export(card.Id, path);
            Shell.ShowToast(Loc.T("Profiles.Exported"), path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Shell.ShowToast(Loc.F("Profiles.ExportFailed", ex.Message), null);
        }
    }

    [RelayCommand]
    private void Import()
    {
        if (AskOpenPath?.Invoke(Loc.T("Profiles.JsonFilter")) is not { } path) return;
        try
        {
            Select(_profiles.Import(path));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever the file holds, the window only says that it could not be imported.
            Shell.ShowToast(Loc.F("Profiles.ImportFailed", ex.Message), null);
        }
    }

    /// <summary>The user looked at what the imported profile does and turns it all on.</summary>
    [RelayCommand]
    private void Confirm()
    {
        if (Selected is { Info.Profile.Unconfirmed: true } card) _profiles.Edit(card.Id, p => p.Unconfirmed = false);
    }

    private void Select(string id)
    {
        Search = "";
        Refresh();
        Selected = Cards.FirstOrDefault(c => c.Id == id);
    }

    // ── Installed games ────────────────────────────────────────────────────

    [RelayCommand]
    private async Task FindGames()
    {
        ShowInstalled = true;
        if (_scanned is not null || Scanning) return;
        Scanning = true;
        OnPropertyChanged(nameof(NoInstalled));
        _scanned = await Task.Run(GameScanner.Scan);
        Scanning = false;
        MarkInstalled();
    }

    [RelayCommand]
    private void CloseInstalled() => ShowInstalled = false;

    partial void OnShowInstalledChanged(bool value) => OnPropertyChanged(nameof(NoInstalled));

    /// <summary>Adds the game to the selected profile.</summary>
    [RelayCommand]
    private void AddInstalled(InstalledGameItem item)
    {
        if (Selected is { } card) AddGame(card.Id, item.Folder);
    }

    /// <summary>A new profile for the game, named after it.</summary>
    [RelayCommand]
    private void CreateForInstalled(InstalledGameItem item)
    {
        var p = Starter(item.Name);
        p.Games = [item.Folder];
        Select(_profiles.Create(p));
    }

    private void MarkInstalled() => FilterInstalled();

    private void FilterInstalled()
    {
        if (_scanned is null) return;
        var query = InstalledSearch.Trim();
        Installed = [.. _scanned
            .Where(g => query.Length == 0 || g.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Select(g => new InstalledGameItem(g, _profiles.All.FirstOrDefault(p => p.Profile.Games.Any(e =>
                string.Equals(System.IO.Path.TrimEndingDirectorySeparator(e), System.IO.Path.TrimEndingDirectorySeparator(g.Folder), StringComparison.OrdinalIgnoreCase)))?.Name))];
        OnPropertyChanged(nameof(NoInstalled));
    }
}

/// <summary>One line of the list an imported profile shows before it is confirmed.</summary>
public sealed record ProfileActionItem(string Text, bool Dangerous)
{
    public static ProfileActionItem From(ProfileAction a)
    {
        var control = a.Control.StartsWith("Touchpad.", StringComparison.Ordinal)
            ? Loc.T($"Control.TouchZone.{a.Control["Touchpad.".Length..]}")
            : Loc.T($"Control.{a.Control}");
        var text = a.Kind switch
        {
            ProfileActionKind.Keys => Loc.F("Profiles.Action.Keys", control, a.Detail),
            ProfileActionKind.Mouse => Loc.F("Profiles.Action.Mouse", control, Loc.T($"Mapping.Mouse.{a.Detail}")),
            ProfileActionKind.Macro => Loc.F("Profiles.Action.Macro", control, a.Detail),
            ProfileActionKind.Cursor => Loc.F("Profiles.Action.Cursor", control),
            _ => Loc.F("Profiles.Action.Game", a.Control),
        };
        return new ProfileActionItem(a.Dangerous ? text + " — " + Loc.T("Profiles.Action.Risky") : text, a.Dangerous);
    }
}
