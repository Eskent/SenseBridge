using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Audio;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Haptics;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using Wpf.Ui.Controls;

namespace SenseBridge.App.ViewModels;

/// <summary>Where the actuators' sound comes from.</summary>
public sealed class HapticsSourceOption(HapticsSource source, SymbolRegular icon) : LocalizedObject
{
    public HapticsSource Source { get; } = source;
    public SymbolRegular Icon { get; } = icon;
    public string Name => Loc.T($"Haptics.Source.{Source}");
    public string Hint => Loc.T($"Haptics.Source.{Source}.Hint");
}

/// <summary>A program whose sound to follow, by its file name; none for the game that switched the profile on.</summary>
public sealed class ProgramOption(string? exe, string? title) : LocalizedObject
{
    public string? Exe { get; } = exe;
    public string Name => Exe is null ? Loc.T("Haptics.Program.ProfileGame") : title is { Length: > 0 } ? $"{Exe} — {title}" : Exe;
}

/// <summary>A Windows sound device to follow.</summary>
public sealed class SoundDeviceOption(AudioEndpoint endpoint) : LocalizedObject
{
    public string Id { get; } = endpoint.Id;
    public string Name => Loc.F(endpoint.Flow == AudioFlow.Render ? "Haptics.Device.Plays" : "Haptics.Device.Hears", endpoint.Name);
}

/// <summary>One band of the live spectrum: its height (0–1) and its frequency label.</summary>
public sealed partial class SpectrumBar(string label) : ObservableObject
{
    public string Label { get; } = label;

    [ObservableProperty] private double _level;
}

/// <summary>Where the controller's sound plays.</summary>
public sealed class SoundOutputOption(SoundOutput output) : LocalizedObject
{
    public SoundOutput Output { get; } = output;
    public string Name => Loc.T($"Sound.Output.{Output}");
}

/// <summary>How much sound waits for the controller.</summary>
public sealed class HapticsBufferOption(string key, int ms) : LocalizedObject
{
    public int Ms { get; } = ms;
    public string Name => Loc.T($"Haptics.Buffer.{key}");
}

/// <summary>
/// Haptics page (SPEC §8.5 item 3, §10.4): where the actuators' sound comes from — what the PC plays, a chosen sound
/// device, or a game through the virtual DualSense — and how it is shaped: gain, the band kept, stereo, balance, the
/// rumble played alongside, the buffer. Settings belong to the active profile and are saved after a short pause; the
/// host applies them. Live levels and the latency come from the host while sound plays.
/// </summary>
public sealed partial class HapticsViewModel : ObservableObject, IDisposable
{
    private const double MinHz = 10, MaxHz = 2000;
    private readonly HostClient _host;
    private readonly ProfileLibrary _profiles;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _saveSound = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly SettingsStore _settings;
    private string _profileId;
    private bool _loading;

    public HapticsViewModel(ShellViewModel shell, HostClient host, ProfileLibrary profiles, SettingsStore settings)
    {
        Shell = shell;
        _host = host;
        _profiles = profiles;
        _settings = settings;
        _saveSound.Tick += (_, _) =>
        {
            _saveSound.Stop();
            SaveSound();
        };
        LoadSound(settings.Current.Sound);
        host.MicrophoneChanged += () => Application.Current?.Dispatcher.BeginInvoke(UpdateMic);
        _save.Tick += (_, _) =>
        {
            _save.Stop();
            Save();
        };
        var active = profiles.Active;
        _profileId = active.Id;
        ProfileName = active.Name;
        RefreshDevices();
        Load(active.Profile.Haptics);
        profiles.Changed += OnProfilesChanged;
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.SelectedDevice)) UpdateStatus();
        };
        host.HapticsChanged += _ => Application.Current?.Dispatcher.BeginInvoke(UpdateStatus);
        Loc.Changed += () =>
        {
            ProfileName = _profiles.Get(_profileId).Name;
            UpdateStatus();
            UpdateMic();
        };
        UpdateStatus();
        UpdateMic();
    }

    // ── Speaker and microphone (Settings, for every profile) ───────────────

    public IReadOnlyList<SoundOutputOption> Outputs { get; } =
        [new(SoundOutput.Auto), new(SoundOutput.Speaker), new(SoundOutput.Headset), new(SoundOutput.Untouched)];

    [ObservableProperty] private SoundOutputOption _selectedOutput = null!;
    [ObservableProperty] private double _speakerVolume = 80;
    [ObservableProperty] private double _headsetVolume = 60;
    [ObservableProperty] private bool _pcSound;
    [ObservableProperty] private bool _muteButtonMutesMic = true;
    [ObservableProperty] private string _micText = "";

    partial void OnSelectedOutputChanged(SoundOutputOption value) => SoundChanged();
    partial void OnSpeakerVolumeChanged(double value) => SoundChanged();
    partial void OnHeadsetVolumeChanged(double value) => SoundChanged();
    partial void OnPcSoundChanged(bool value) => SoundChanged();
    partial void OnMuteButtonMutesMicChanged(bool value) => SoundChanged();

    private bool _loadingSound;

    private void LoadSound(SoundSettings s)
    {
        _loadingSound = true;
        SelectedOutput = Outputs.FirstOrDefault(o => o.Output == s.Output) ?? Outputs[0];
        SpeakerVolume = Math.Clamp(s.SpeakerVolume, 0, 100);
        HeadsetVolume = Math.Clamp(s.HeadsetVolume, 0, 100);
        PcSound = s.PcSound;
        MuteButtonMutesMic = s.MuteButtonMutesMic;
        _loadingSound = false;
    }

    private void SoundChanged()
    {
        if (_loadingSound) return;
        _saveSound.Stop();
        _saveSound.Start();
    }

    private void SaveSound()
    {
        var sound = new SoundSettings
        {
            Output = SelectedOutput.Output,
            SpeakerVolume = (int)Math.Round(SpeakerVolume),
            HeadsetVolume = (int)Math.Round(HeadsetVolume),
            PcSound = PcSound,
            MuteButtonMutesMic = MuteButtonMutesMic,
        };
        _settings.Update(s => s with { Sound = sound });
        _host.ReloadSettings();
    }

    private void UpdateMic() => MicText = _host.MicMuted ? Loc.T("Haptics.MicMuted") : "";

    public ShellViewModel Shell { get; }

    public IReadOnlyList<HapticsSourceOption> Sources { get; } =
    [
        new(HapticsSource.Off, SymbolRegular.DismissCircle24),
        new(HapticsSource.System, SymbolRegular.Speaker224),
        new(HapticsSource.Device, SymbolRegular.HeadphonesSoundWave24),
        new(HapticsSource.Game, SymbolRegular.Games24),
        new(HapticsSource.App, SymbolRegular.AppGeneric24),
    ];

    public IReadOnlyList<HapticsBufferOption> Buffers { get; } = [new("Short", 5), new("Normal", 10), new("Stable", 30)];

    [ObservableProperty] private IReadOnlyList<SoundDeviceOption> _devices = [];
    [ObservableProperty] private HapticsSourceOption _selectedSource = null!;
    [ObservableProperty] private SoundDeviceOption? _selectedDevice;
    [ObservableProperty] private HapticsBufferOption _selectedBuffer = null!;
    [ObservableProperty] private double _gain = 100;
    [ObservableProperty] private double _highPass = 20;
    [ObservableProperty] private double _lowPass = 400;
    [ObservableProperty] private bool _stereo = true;
    [ObservableProperty] private double _balance;
    [ObservableProperty] private double _rumble = 100;
    [ObservableProperty] private double _buttonClicks;
    [ObservableProperty] private double _triggerTicks;
    [ObservableProperty] private double _stickBumps;
    [ObservableProperty] private bool _rumbleToTriggers;
    [ObservableProperty] private bool _hapticsToTriggers;

    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isSounding;
    [ObservableProperty] private bool _canTest;
    [ObservableProperty] private bool _showDevices;
    [ObservableProperty] private bool _showGameHint;
    [ObservableProperty] private bool _showPrograms;
    [ObservableProperty] private IReadOnlyList<ProgramOption> _programs = [];
    [ObservableProperty] private ProgramOption? _selectedProgram;
    [ObservableProperty] private double _leftLevel;
    [ObservableProperty] private double _rightLevel;
    [ObservableProperty] private string _latencyText = "";

    /// <summary>The band kept, drawn over 10 Hz–2 kHz (log) on a 300 × 80 canvas.</summary>
    public PointCollection Response { get; } = [];

    /// <summary>What the actuators play, band by band (25 Hz – 630 Hz), falling smoothly between updates.</summary>
    public IReadOnlyList<SpectrumBar> Spectrum { get; } =
        [.. HapticsPlayer.SpectrumFrequencies.Select(hz => new SpectrumBar(hz.ToString("0", CultureInfo.InvariantCulture)))];

    public string ProfileText => Loc.F("Haptics.ForProfile", ProfileName);

    partial void OnProfileNameChanged(string value) => OnPropertyChanged(nameof(ProfileText));

    partial void OnSelectedSourceChanged(HapticsSourceOption value)
    {
        ShowDevices = value.Source == HapticsSource.Device;
        ShowGameHint = value.Source == HapticsSource.Game;
        ShowPrograms = value.Source == HapticsSource.App;
        if (ShowPrograms && Programs.Count == 0) RefreshPrograms();
        Changed();
    }

    partial void OnSelectedDeviceChanged(SoundDeviceOption? value) => Changed();
    partial void OnSelectedProgramChanged(ProgramOption? value) => Changed();

    /// <summary>Programs with a window, by file name: the ones that can play sound worth feeling.</summary>
    [RelayCommand]
    private void RefreshPrograms()
    {
        var keep = SelectedProgram?.Exe ?? _profiles.Get(_profileId).Profile.Haptics.App;
        var list = new List<ProgramOption> { new(null, null) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in System.Diagnostics.Process.GetProcesses().OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase))
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle == 0 || process.Id == Environment.ProcessId) continue;
                    var exe = process.ProcessName + ".exe";
                    if (seen.Add(exe)) list.Add(new ProgramOption(exe, process.MainWindowTitle));
                }
                catch (InvalidOperationException)
                {
                    // Exited while we looked.
                }
            }
        }
        // A program chosen earlier that is not running now stays selectable.
        if (keep is { Length: > 0 } && !seen.Contains(keep)) list.Insert(1, new ProgramOption(keep, null));
        var loading = _loading;
        _loading = true;
        Programs = list;
        SelectedProgram = list.FirstOrDefault(p => string.Equals(p.Exe, keep, StringComparison.OrdinalIgnoreCase)) ?? list[0];
        _loading = loading;
    }
    partial void OnSelectedBufferChanged(HapticsBufferOption value) => Changed();
    partial void OnGainChanged(double value) => Changed();
    partial void OnStereoChanged(bool value) => Changed();
    partial void OnBalanceChanged(double value) => Changed();
    partial void OnRumbleChanged(double value) => Changed();
    partial void OnButtonClicksChanged(double value) => Changed();
    partial void OnTriggerTicksChanged(double value) => Changed();
    partial void OnStickBumpsChanged(double value) => Changed();
    partial void OnRumbleToTriggersChanged(bool value) => Changed();
    partial void OnHapticsToTriggersChanged(bool value) => Changed();

    partial void OnHighPassChanged(double value)
    {
        if (LowPass < value * 2) LowPass = Math.Min(1000, value * 2);
        DrawResponse();
        Changed();
    }

    partial void OnLowPassChanged(double value)
    {
        if (HighPass > value / 2) HighPass = Math.Max(10, value / 2);
        DrawResponse();
        Changed();
    }

    /// <summary>A two-second sweep on the selected controller.</summary>
    [RelayCommand]
    private void Test()
    {
        if (Shell.Session is { } session) _host.TestHaptics(session);
    }

    /// <summary>Plays a WAV file on the selected controller's actuators.</summary>
    [RelayCommand]
    private void PlayFile()
    {
        if (Shell.Session is not { } session) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = Loc.T("Haptics.FileFilter") + "|*.wav", CheckFileExists = true };
        if (dialog.ShowDialog() == true) _host.PlayHapticsFile(session, dialog.FileName);
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        var keep = SelectedDevice?.Id ?? _profiles.Get(_profileId).Profile.Haptics.Device;
        try
        {
            Devices = [.. AudioEndpoints.List(AudioFlow.Render).Concat(AudioEndpoints.List(AudioFlow.Capture)).Select(e => new SoundDeviceOption(e))];
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Devices = [];
        }
        _loading = true;
        SelectedDevice = Devices.FirstOrDefault(d => d.Id == keep);
        _loading = false;
    }

    [RelayCommand]
    private void OpenEmulation() => Shell.Navigate("virtual");

    /// <summary>Called by the page each frame: the meters fall smoothly between the host's 10 updates a second.</summary>
    public void Render(IControllerView? session)
    {
        double left = 0, right = 0;
        var sounding = false;
        if (session is RemoteController { HapticsStatus: null } remote &&
            Environment.TickCount64 - remote.HapticsLevels.At < 400)
        {
            var levels = remote.HapticsLevels;
            (left, right, sounding) = (levels.Left, levels.Right, levels.Sounding);
            // Measured from the moment the source's sound is heard, so it can only be shown while one plays.
            LatencyText = sounding && levels.LatencyMs > 0
                ? Loc.F("Haptics.Latency", levels.LatencyMs.ToString("0", CultureInfo.CurrentCulture))
                : "";
        }
        if (sounding != IsSounding)
        {
            IsSounding = sounding;
            UpdateStatus();
        }
        LeftLevel = Math.Max(left, LeftLevel * 0.85);
        var fresh = session is RemoteController { HapticsStatus: null } live && Environment.TickCount64 - live.HapticsLevels.At < 400;
        for (var b = 0; b < Spectrum.Count; b++)
        {
            // A band's peak shown on a gentle curve, so quiet detail still shows.
            var level = fresh ? Math.Sqrt(Math.Clamp(((RemoteController)session!).HapticsSpectrum[b] * 1.6, 0, 1)) : 0;
            Spectrum[b].Level = Math.Max(level, Spectrum[b].Level * 0.85);
        }
        RightLevel = Math.Max(right, RightLevel * 0.85);
    }

    private void OnProfilesChanged()
    {
        var active = _profiles.Active;
        ProfileName = active.Name;
        if (active.Id == _profileId) return;
        if (_save.IsEnabled)
        {
            _save.Stop();
            Save();
        }
        _profileId = active.Id;
        Load(active.Profile.Haptics);
    }

    private void UpdateStatus()
    {
        var session = Shell.Session as RemoteController;
        var status = session?.HapticsStatus;
        IsPlaying = session is not null && status is null;
        CanTest = session is { Kind: ControllerKind.DualSense or ControllerKind.DualSenseEdge, Transport: Transport.Usb, IsSimulated: false } &&
                  status is not ("no-device" or "channels" or "unsupported" or "bluetooth");
        Status = session is null ? Loc.T("Haptics.Status.NoController")
            : status is null ? Loc.T(IsSounding ? "Haptics.Status.Playing" : "Haptics.Status.Ready")
            : status.StartsWith("failed:", StringComparison.Ordinal) ? FailureText(status["failed:".Length..])
            : Loc.T($"Haptics.Status.{StatusKey(status)}");
        if (!IsPlaying) LatencyText = "";
    }

    /// <summary>What happened and what to do; SenseBridge tries again by itself a few seconds later.</summary>
    private static string FailureText(string code) => code switch
    {
        FailureCode.AudioBusy => Loc.T("Haptics.Status.Error.Busy"),
        FailureCode.AudioGone => Loc.T("Haptics.Status.Error.Gone"),
        FailureCode.Denied => Loc.T("Haptics.Status.Error.Denied"),
        _ => Loc.T("Haptics.Status.Failed"),
    };

    private static string StatusKey(string status) => status switch
    {
        "off" => "Off",
        "unsupported" => "Unsupported",
        "bluetooth" => "Bluetooth",
        "no-device" => "NoDevice",
        "channels" => "Channels",
        "no-game" => "NoGame",
        "no-app" => "NoApp",
        _ => "Starting",
    };

    private void Load(HapticsSettings s)
    {
        _loading = true;
        SelectedSource = Sources.FirstOrDefault(o => o.Source == s.Source) ?? Sources[0];
        SelectedDevice = Devices.FirstOrDefault(d => d.Id == s.Device);
        if (s.Source == HapticsSource.App || Programs.Count > 0) RefreshPrograms();
        SelectedProgram = Programs.FirstOrDefault(p => string.Equals(p.Exe, s.App, StringComparison.OrdinalIgnoreCase)) ?? (Programs.Count > 0 ? Programs[0] : null);
        SelectedBuffer = Buffers.OrderBy(b => Math.Abs(b.Ms - s.BufferMs)).First();
        Gain = Math.Clamp(s.Gain, 0, 2) * 100;
        HighPass = Math.Clamp(s.HighPass, 10, 200);
        LowPass = Math.Clamp(s.LowPass, 60, 1000);
        Stereo = s.Stereo;
        Balance = Math.Clamp(s.Balance, -1, 1) * 100;
        Rumble = Math.Clamp(s.Rumble, 0, 2) * 100;
        ButtonClicks = Math.Clamp(s.ButtonClicks, 0, 1) * 100;
        TriggerTicks = Math.Clamp(s.TriggerTicks, 0, 1) * 100;
        StickBumps = Math.Clamp(s.StickBumps, 0, 1) * 100;
        RumbleToTriggers = s.RumbleToTriggers;
        HapticsToTriggers = s.HapticsToTriggers;
        _loading = false;
        DrawResponse();
    }

    private HapticsSettings Current() => new()
    {
        Source = SelectedSource.Source,
        Device = SelectedDevice?.Id,
        App = SelectedProgram?.Exe,
        Gain = Math.Round(Gain) / 100,
        HighPass = Math.Round(HighPass),
        LowPass = Math.Round(LowPass),
        Stereo = Stereo,
        Balance = Math.Round(Balance) / 100,
        Rumble = Math.Round(Rumble) / 100,
        BufferMs = SelectedBuffer.Ms,
        ButtonClicks = Math.Round(ButtonClicks) / 100,
        TriggerTicks = Math.Round(TriggerTicks) / 100,
        StickBumps = Math.Round(StickBumps) / 100,
        RumbleToTriggers = RumbleToTriggers,
        HapticsToTriggers = HapticsToTriggers,
    };

    private void Changed()
    {
        if (_loading) return;
        _save.Stop();
        _save.Start();
    }

    private void Save()
    {
        var s = Current();
        if (_profiles.Exists(_profileId)) _profiles.Edit(_profileId, p => p.Haptics = s);
    }

    /// <summary>The high-pass and low-pass filters' response, as the host applies them at 48 kHz.</summary>
    private void DrawResponse()
    {
        var hp = Biquad.HighPass(48_000, HighPass);
        var lp = Biquad.LowPass(48_000, LowPass);
        Response.Clear();
        for (var i = 0; i <= 60; i++)
        {
            var hz = MinHz * Math.Pow(MaxHz / MinHz, i / 60.0);
            var gain = hp.Response(48_000, hz) * lp.Response(48_000, hz);
            Response.Add(new Point(i * 5, 80 - Math.Min(1.15, gain) / 1.15 * 76));
        }
    }

    public void Dispose()
    {
        if (_save.IsEnabled)
        {
            _save.Stop();
            Save();
        }
        if (_saveSound.IsEnabled)
        {
            _saveSound.Stop();
            SaveSound();
        }
    }
}
