using System.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Virtual;

namespace SenseBridge.App.ViewModels;

/// <summary>Something on Home that needs the user, with what to do about it.</summary>
public sealed record HomeAttention(string Title, string Text, string? ActionText = null, IRelayCommand? Action = null, object? Parameter = null);

/// <summary>
/// Home (SPEC §8.5 item 1, stage 2): it answers three questions — is the controller all right, what do games see, which
/// profile runs — with the quick choices for the last two, and lists what needs attention only when something does.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private const int ProfileChipCount = 4;
    private readonly HostClient _host;

    public HomeViewModel(ShellViewModel shell, LightingViewModel lighting, VirtualDevicesViewModel emulation, HostClient host)
    {
        Shell = shell;
        Lighting = lighting;
        Emulation = emulation;
        _host = host;
        var dispatcher = Application.Current?.Dispatcher;
        shell.PropertyChanged += OnShellChanged;
        emulation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VirtualDevicesViewModel.Drivers)) Update();
        };
        shell.EmulationChanged += (_, _) => Update();
        shell.Profiles.Changed += Update;
        host.MicrophoneChanged += () => dispatcher?.BeginInvoke(Update);
        Loc.Changed += Update;
        Update();
    }

    public ShellViewModel Shell { get; }
    public LightingViewModel Lighting { get; }

    /// <summary>The Emulation page's choice of what games see: the same chips, the same rules.</summary>
    public VirtualDevicesViewModel Emulation { get; }

    [ObservableProperty] private IReadOnlyList<HomeAttention> _attention = [];
    [ObservableProperty] private bool _hasAttention;

    /// <summary>"Switched on by itself for game.exe" while a game's profile runs, else null.</summary>
    [ObservableProperty] private string? _profileCaption;

    /// <summary>The running profile, the chosen one and the most recent others.</summary>
    [ObservableProperty] private IReadOnlyList<ProfileMenuItem> _profileChips = [];
    [ObservableProperty] private bool _hasMoreProfiles;
    [ObservableProperty] private ProfileMenuItem? _selectedProfileChip;
    private bool _syncing;

    /// <summary>"The PC microphone is muted by the Mute button", or null.</summary>
    [ObservableProperty] private string? _micText;

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.HasConflicts) or nameof(ShellViewModel.ConflictTitle) or nameof(ShellViewModel.ConflictText)
            or nameof(ShellViewModel.SteamRunning) or nameof(ShellViewModel.SelectedDevice) or nameof(ShellViewModel.ProfileMenu))
            Update();
    }

    private void Update()
    {
        var items = new List<HomeAttention>();
        if (Shell.HasConflicts) items.Add(new(Shell.ConflictTitle, Shell.ConflictText));

        // Drivers matter only to someone who wants emulation: the running profile asks for it.
        var profile = Shell.Profiles.Active;
        var missing = Emulation.Drivers.Where(d => !d.Installed).Select(d => d.Product).ToList();
        if (profile.Profile.Emulation != EmulationMode.Off && missing.Count > 0)
            items.Add(new(Loc.T("Home.Attention.DriversTitle"),
                Loc.F("Home.Attention.DriversText", profile.Name, ModeName(profile.Profile.Emulation), string.Join(", ", missing)),
                Loc.T("Home.OpenEmulation"), GoCommand, "virtual"));

        // Steam Input next to a virtual controller: the usual cause of a controller seen twice.
        if (Shell.SteamRunning && Shell.SelectedDevice?.Emulation is { } mode && mode != EmulationMode.Off)
            items.Add(new(Loc.T("Home.Attention.SteamTitle"), Loc.T("Home.SteamIsRunningIfIts")));

        Attention = items;
        HasAttention = items.Count > 0;

        ProfileCaption = Shell.Profiles.Game is { } game && profile.Id != Shell.Profiles.BaseId ? Loc.F("Home.ProfileByGame", game) : null;
        var lastUsed = Shell.Profiles.LastUsed;
        var ordered = Shell.ProfileMenu
            .OrderByDescending(p => p.IsRunning)
            .ThenByDescending(p => p.IsChosen)
            .ThenByDescending(p => lastUsed.TryGetValue(p.Id, out var at) ? at : DateTimeOffset.MinValue)
            .ToList();
        _syncing = true;
        ProfileChips = [.. ordered.Take(ProfileChipCount)];
        SelectedProfileChip = ProfileChips.FirstOrDefault(p => p.IsRunning);
        _syncing = false;
        HasMoreProfiles = ordered.Count > ProfileChipCount;

        MicText = _host.MicMuted ? Loc.T("Home.MicMuted") : null;
    }

    /// <summary>A chip was clicked: that profile becomes the user's choice (the host answers with the switch).</summary>
    partial void OnSelectedProfileChipChanged(ProfileMenuItem? value)
    {
        if (_syncing || value is null || value.IsRunning) return;
        Shell.ChooseProfileCommand.Execute(value);
    }

    private static string ModeName(EmulationMode mode) => mode switch
    {
        EmulationMode.Xbox360 => Loc.T("Emulation.Mode.Xbox360"),
        EmulationMode.DualShock4 => Loc.T("Emulation.Mode.DualShock4"),
        EmulationMode.DualSense => Loc.T("Emulation.Mode.DualSense"),
        _ => Loc.T("Emulation.Mode.Off"),
    };

    [RelayCommand]
    private void Go(string key) => Shell.Navigate(key);
}
