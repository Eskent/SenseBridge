using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Logging;
using SenseBridge.Protocol;

namespace SenseBridge.App.ViewModels;

/// <summary>
/// Lab page (SPEC §8.2): everything the controller sends and receives, for testing and support. The page pushes live
/// drawing itself once per frame from the state snapshot; this view model owns text, controls and commands.
/// Output goes to the host, which adds the lighting scene and sends it to the controller.
/// </summary>
public sealed partial class LabViewModel : ObservableObject, IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly HostClient _host;
    private readonly ShellViewModel _shell;
    private readonly DispatcherTimer _pulseTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly double[] _rateHistory = new double[60];
    private int _rateCount;
    private OutputState _output = OutputState.Default;
    private bool _loading;
    private bool _recordingFromHost;

    public LabViewModel(HostClient host, ShellViewModel shell)
    {
        _host = host;
        _shell = shell;
        LeftTrigger.EffectChanged += () =>
        {
            _output.LeftTrigger = LeftTrigger.Effect;
            Push();
        };
        RightTrigger.EffectChanged += () =>
        {
            _output.RightTrigger = RightTrigger.Effect;
            Push();
        };
        _pulseTimer.Tick += (_, _) =>
        {
            _pulseTimer.Stop();
            _output.RumbleLeft = (byte)RumbleLeft;
            _output.RumbleRight = (byte)RumbleRight;
            Push();
        };
        var dispatcher = Dispatcher.CurrentDispatcher;
        _host.Recording += (on, _, count) => dispatcher.BeginInvoke(() => OnRecording(on, count));
        _host.Notice += (kind, title, _, path) => dispatcher.BeginInvoke(() =>
        {
            if (kind == Ipc.NoticeKind.Saved && title == "session") RecordText = Loc.F("Lab.Saved", AppLog.Masker.Mask(path ?? ""));
        });
        shell.SessionChanged += OnSessionChanged;
        Loc.Changed += OnLanguageChanged;
        OnSessionChanged();
    }

    public IControllerView? Session => _shell.Session;
    public TriggerEditorViewModel LeftTrigger { get; } = new("L2");
    public TriggerEditorViewModel RightTrigger { get; } = new("R2");

    /// <summary>Input rate history for the sparkline, oldest first (Hz).</summary>
    public ReadOnlySpan<double> RateHistory => _rateHistory.AsSpan(0, _rateCount);

    /// <summary>Raised when <see cref="RateHistory"/> got a new sample.</summary>
    public event Action? RateSampled;

    [ObservableProperty] private bool _hasDevice;
    [ObservableProperty] private string _deviceTitle = Loc.T("Shell.NoController");
    [ObservableProperty] private string _deviceSummary = "";
    [ObservableProperty] private string _macText = "";
    [ObservableProperty] private string _firmwareText = "";
    [ObservableProperty] private string _hardwareText = "";
    [ObservableProperty] private string _calibrationText = "";
    [ObservableProperty] private string _inputRateText = "—";
    [ObservableProperty] private string _jitterText = "—";
    [ObservableProperty] private string _lostText = "—";
    [ObservableProperty] private string _outputText = "—";
    [ObservableProperty] private double _battery = double.NaN;
    [ObservableProperty] private bool _isSimpleMode;
    [ObservableProperty] private string _pressedText = " ";
    [ObservableProperty] private string _sticksText = "—";
    [ObservableProperty] private string _touch1Text = "—";
    [ObservableProperty] private string _touch2Text = "—";
    [ObservableProperty] private string _inHeader = Loc.T("Lab.LastInput");
    [ObservableProperty] private string _inHex = "—";
    [ObservableProperty] private string _outHeader = Loc.T("Lab.LastOutput");
    [ObservableProperty] private string _outHex = "—";
    [ObservableProperty] private string _lightbarText = "";
    [ObservableProperty] private double _motorLeftLevel;
    [ObservableProperty] private double _motorRightLevel;

    [ObservableProperty] private double _rumbleLeft;
    [ObservableProperty] private double _rumbleRight;

    [ObservableProperty] private bool _isRecording;
    [ObservableProperty]
    private string _recordText =
        Loc.T("Lab.RecordHint");

    private void OnSessionChanged()
    {
        StopRecording();
        HasDevice = Session is not null;
        _rateCount = 0;
        UpdateDeviceTexts();
        if (Session is { } s) LoadOutput(s.GetOutput());
    }

    private void OnLanguageChanged()
    {
        UpdateDeviceTexts();
        if (!IsRecording) RecordText = Loc.T("Lab.RecordHint");
        InHeader = Loc.T("Lab.LastInput");
        OutHeader = Loc.T("Lab.LastOutput");
    }

    private void UpdateDeviceTexts()
    {
        var s = Session;
        if (s is null)
        {
            DeviceTitle = Loc.T("Shell.NoController");
            DeviceSummary = Loc.T("Lab.ConnectToSee");
            return;
        }
        var info = s.Info;
        DeviceTitle = ShellViewModel.KindName(s.Kind);
        DeviceSummary = Loc.T(s.Transport == Transport.Usb ? "Transport.Usb" : "Transport.Bluetooth") + (s.IsSimulated ? Loc.T("Lab.DemoRecording") : "");
        MacText = AppLog.Masker.Mask(info.MacAddress ?? Loc.T("Lab.Unknown"));
        FirmwareText = info.FirmwareVersion ?? Loc.T("Lab.Unknown");
        HardwareText = info.HardwareVersion ?? Loc.T("Lab.Unknown");
        CalibrationText = Loc.T(info.CalibrationOk ? "Lab.Calibrated" : "Lab.NotCalibrated");
    }

    // ── Per-frame text (called by the page about 10 times a second) ────────

    public void UpdateText(in ControllerState st, in OutputState o)
    {
        var s = Session;
        if (s is null) return;

        IsSimpleMode = st.SimpleMode;
        PressedText = st.Buttons == Buttons.None ? Loc.T("Lab.NoButtons") : st.Buttons.ToString().Replace(",", " ·", StringComparison.Ordinal);
        SticksText = Loc.F("Lab.Sticks", st.LeftX, st.LeftY, st.RightX, st.RightY, st.L2, st.R2);
        Touch1Text = Touch(st.Touch0);
        Touch2Text = Touch(st.Touch1);

        var stats = s.Stats;
        var inRate = stats.Input;
        InputRateText = inRate.Hz.ToString("0", Inv);
        JitterText = inRate.Total > 1 ? string.Create(Inv, $"{inRate.MinIntervalMs:0.0}–{inRate.MaxIntervalMs:0.0}") : "—";
        LostText = inRate.Lost.ToString(Inv);
        OutputText = stats.OutputReports.ToString(Inv);
        Battery = st.BatteryPercent;
        LightbarText = string.Create(Inv, $"#{o.LightbarR:X2}{o.LightbarG:X2}{o.LightbarB:X2}");
        MotorLeftLevel = o.RumbleLeft / 255.0;
        MotorRightLevel = o.RumbleRight / 255.0;

        var lastIn = stats.LastInput;
        InHeader = lastIn.Length > 0 ? Loc.F("Lab.LastInputHeader", lastIn[0], lastIn.Length) : Loc.T("Lab.LastInput");
        InHex = lastIn.Length > 0 ? Hex(lastIn) : "—";
        var lastOut = stats.LastOutput;
        OutHeader = lastOut.Length > 0 ? Loc.F("Lab.LastOutputHeader", lastOut[0], lastOut.Length) : Loc.T("Lab.LastOutput");
        OutHex = lastOut.Length > 0 ? Hex(lastOut) : "—";
    }

    /// <summary>Adds one input-rate sample to the sparkline (called twice a second).</summary>
    public void SampleRate()
    {
        var s = Session;
        if (s is null) return;
        var hz = s.Stats.Input.Hz;
        if (_rateCount == _rateHistory.Length)
        {
            Array.Copy(_rateHistory, 1, _rateHistory, 0, _rateHistory.Length - 1);
            _rateCount--;
        }
        _rateHistory[_rateCount++] = hz;
        RateSampled?.Invoke();
    }

    private static string Touch(in TouchPoint t) => t.Active ? string.Create(Inv, $"x {t.X,4}  y {t.Y,4}") : "—";

    private static string Hex(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 3 + 64);
        for (var i = 0; i < data.Length; i += 16)
        {
            sb.Append(i.ToString("X2", Inv)).Append("  ");
            var end = Math.Min(i + 16, data.Length);
            for (var j = i; j < end; j++) sb.Append(data[j].ToString("X2", Inv)).Append(' ');
            if (end < data.Length) sb.Append('\n');
        }
        return sb.ToString();
    }

    // ── Output ─────────────────────────────────────────────────────────────

    // ── Controller check: two minutes, step by step ────────────────────────

    private ControllerCheck? _check;
    private CheckStep? _shownStep;
    private long _lastCheckText;
    private readonly DispatcherTimer _checkPulse = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _pulseLeft;
    private bool _checkOutputOn;

    [ObservableProperty] private bool _isChecking;
    [ObservableProperty] private bool _checkDone;
    [ObservableProperty] private bool _checkIsManual;
    [ObservableProperty] private string _checkTitle = "";
    [ObservableProperty] private string _checkText = "";
    [ObservableProperty] private string _checkProgress = "";
    [ObservableProperty] private string _checkSummary = "";

    /// <summary>Saves a text file (set by the page); null when cancelled.</summary>
    public Func<string, string?>? AskSaveText { get; set; }

    [RelayCommand]
    private void StartCheck()
    {
        if (Session is not { } s) return;
        _check = new ControllerCheck(s.Kind, s.Transport);
        _shownStep = null;
        CheckDone = false;
        IsChecking = true;
        ShowCheckStep();
    }

    /// <summary>Each new controller state (up to 60 a second): the check measures; the text follows a few times a second.</summary>
    public void FeedCheck(in ControllerState state)
    {
        if (_check is null || _check.Done) return;
        _check.Feed(state, Environment.TickCount64);
        if (_check.Current != _shownStep || _check.Done) ShowCheckStep();
        else if (Environment.TickCount64 - _lastCheckText > 150)
        {
            _lastCheckText = Environment.TickCount64;
            CheckProgress = CheckProgressText();
        }
    }

    [RelayCommand]
    private void CheckYes() => AnswerCheck(() => _check?.Answer(true));

    [RelayCommand]
    private void CheckNo() => AnswerCheck(() => _check?.Answer(false));

    [RelayCommand]
    private void CheckSkip() => AnswerCheck(() => _check?.Skip());

    private void AnswerCheck(Action answer)
    {
        answer();
        ShowCheckStep();
    }

    [RelayCommand]
    private void CloseCheck()
    {
        StopCheckOutput();
        _check = null;
        IsChecking = false;
    }

    [RelayCommand]
    private void SaveCheck()
    {
        if (_check is null || Session is not { } s) return;
        var name = string.Create(Inv, $"SenseBridge-controller-check-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        if (AskSaveText?.Invoke(name) is not { } path) return;
        var report = _check.Report(AppInfo.Version, ProblemReport.WindowsVersion(), s.Info.FirmwareVersion, s.Info.HardwareVersion,
            s.Stats.Input.Hz, s.Stats.Input.Lost);
        try
        {
            File.WriteAllText(path, report);
            _shell.ShowToast(Loc.T("Lab.Check.Saved"), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Controller check result could not be saved");
            _shell.ShowToast(Loc.T("Settings.BackupFailed"), null);
        }
    }

    private void ShowCheckStep()
    {
        if (_check is null) return;
        StopCheckOutput();
        if (_check.Done)
        {
            CheckDone = true;
            CheckIsManual = false;
            CheckTitle = Loc.T("Lab.Check.DoneTitle");
            CheckText = Loc.T("Lab.Check.DoneText");
            CheckProgress = "";
            CheckSummary = string.Join(Environment.NewLine, Enum.GetValues<CheckStep>().Select(step =>
                $"{OutcomeMark(_check.OutcomeOf(step))}  {StepName(step)}"));
            return;
        }
        var current = _check.Current;
        _shownStep = current;
        CheckIsManual = ControllerCheck.IsManual(current);
        CheckTitle = Loc.F("Lab.Check.StepTitle", (int)current + 1, Enum.GetValues<CheckStep>().Length, StepName(current));
        CheckText = current switch
        {
            CheckStep.Buttons => Loc.T("Lab.Check.ButtonsText"),
            CheckStep.Sticks => Loc.T("Lab.Check.SticksText"),
            CheckStep.Triggers => Loc.T("Lab.Check.TriggersText"),
            CheckStep.Touchpad => Loc.T("Lab.Check.TouchpadText"),
            CheckStep.Motion => Loc.T("Lab.Check.MotionText"),
            CheckStep.Rumble => Loc.T("Lab.Check.RumbleText"),
            CheckStep.AdaptiveTriggers => Loc.T("Lab.Check.AdaptiveTriggersText"),
            _ => Loc.T("Lab.Check.LightsText"),
        };
        CheckProgress = CheckProgressText();
        StartCheckOutput(current);
    }

    private string CheckProgressText()
    {
        if (_check is null) return "";
        return _check.Current switch
        {
            CheckStep.Buttons => Loc.F("Lab.Check.ButtonsLeft", string.Join(", ", Enum.GetValues<Buttons>()
                .Where(b => b != Buttons.None && _check.Missing.HasFlag(b)).Select(b => Loc.T($"Control.{b}")))),
            CheckStep.Sticks => Loc.F("Lab.Check.SticksProgress", _check.LeftCoverage.ToString("P0", Inv), _check.RightCoverage.ToString("P0", Inv)),
            CheckStep.Triggers => Loc.F("Lab.Check.TriggersProgress", _check.L2.Max, _check.R2.Max),
            CheckStep.Touchpad => Loc.F("Lab.Check.TouchpadProgress", System.Numerics.BitOperations.PopCount((uint)_check.Quarters)),
            CheckStep.Motion => Loc.T(_check.WaitingForStill ? "Lab.Check.MotionStill" : "Lab.Check.MotionTurn"),
            _ => "",
        };
    }

    private static string StepName(CheckStep step) => step switch
    {
        CheckStep.Buttons => Loc.T("Lab.Check.Buttons"),
        CheckStep.Sticks => Loc.T("Lab.Check.Sticks"),
        CheckStep.Triggers => Loc.T("Lab.Check.Triggers"),
        CheckStep.Touchpad => Loc.T("Lab.Check.Touchpad"),
        CheckStep.Motion => Loc.T("Lab.Check.Motion"),
        CheckStep.Rumble => Loc.T("Lab.Check.Rumble"),
        CheckStep.AdaptiveTriggers => Loc.T("Lab.Check.AdaptiveTriggers"),
        _ => Loc.T("Lab.Check.Lights"),
    };

    private static string OutcomeMark(CheckOutcome outcome) => outcome switch
    {
        CheckOutcome.Passed => "✓",
        CheckOutcome.Failed => "✗",
        _ => "–",
    };

    /// <summary>What a step to feel needs: the motors in turn, or resistance in both triggers.</summary>
    private void StartCheckOutput(CheckStep step)
    {
        if (step == CheckStep.Rumble)
        {
            _checkOutputOn = true;
            _checkPulse.Tick -= OnCheckPulse;
            _checkPulse.Tick += OnCheckPulse;
            _checkPulse.Start();
            OnCheckPulse(null, EventArgs.Empty);
        }
        else if (step == CheckStep.AdaptiveTriggers)
        {
            var weapon = TriggerEffect.Off;
            if (Triggers.TriggerModes.TryBuild("weapon", [2, 6, 8], ref weapon))
            {
                _checkOutputOn = true;
                _output.LeftTrigger = _output.RightTrigger = weapon;
                Push();
            }
        }
    }

    private void OnCheckPulse(object? sender, EventArgs e)
    {
        _pulseLeft = !_pulseLeft;
        _output.RumbleLeft = (byte)(_pulseLeft ? 200 : 0);
        _output.RumbleRight = (byte)(_pulseLeft ? 0 : 200);
        Push();
    }

    private void StopCheckOutput()
    {
        _checkPulse.Stop();
        // Only what the check itself switched on is switched off again.
        if (!_checkOutputOn) return;
        _checkOutputOn = false;
        _output.RumbleLeft = _output.RumbleRight = 0;
        _output.LeftTrigger = _output.RightTrigger = TriggerEffect.Off;
        Push();
    }

    private void Push()
    {
        if (_loading || Session is null) return;
        _host.SetOutput(Session, _output);
    }

    private void LoadOutput(in OutputState o)
    {
        _loading = true;
        _output = o;
        RumbleLeft = o.RumbleLeft;
        RumbleRight = o.RumbleRight;
        LeftTrigger.ShowExisting(o.LeftTrigger);
        RightTrigger.ShowExisting(o.RightTrigger);
        _loading = false;
    }

    partial void OnRumbleLeftChanged(double value) => RumbleChanged();
    partial void OnRumbleRightChanged(double value) => RumbleChanged();

    private void RumbleChanged()
    {
        if (_loading) return;
        _output.RumbleLeft = (byte)RumbleLeft;
        _output.RumbleRight = (byte)RumbleRight;
        Push();
    }

    [RelayCommand]
    private void PulseRumble()
    {
        _output.RumbleLeft = (byte)Math.Max(RumbleLeft, 160);
        _output.RumbleRight = (byte)Math.Max(RumbleRight, 160);
        Push();
        _pulseTimer.Stop();
        _pulseTimer.Start();
    }

    [RelayCommand]
    private void StopRumble()
    {
        _pulseTimer.Stop();
        _loading = true;
        RumbleLeft = RumbleRight = 0;
        _loading = false;
        _output.RumbleLeft = _output.RumbleRight = 0;
        Push();
    }

    [RelayCommand]
    private void ReleaseTriggers()
    {
        LeftTrigger.Reset();
        RightTrigger.Reset();
        _output.LeftTrigger = TriggerEffect.Off;
        _output.RightTrigger = TriggerEffect.Off;
        Push();
    }

    // ── Recording ──────────────────────────────────────────────────────────

    partial void OnIsRecordingChanged(bool value)
    {
        if (_recordingFromHost) return;
        if (value)
        {
            if (Session is null)
            {
                IsRecording = false;
                return;
            }
            _host.StartRecording(Session);
            RecordText = Loc.T("Lab.RecordingNow");
        }
        else
        {
            _host.StopRecording();
        }
    }

    private void StopRecording()
    {
        if (IsRecording) _host.StopRecording();
    }

    private void OnRecording(bool on, long count)
    {
        _recordingFromHost = true;
        IsRecording = on;
        _recordingFromHost = false;
        if (on) RecordText = Loc.F("Lab.RecordingCount", count);
    }

    public void Dispose()
    {
        StopRecording();
        _pulseTimer.Stop();
    }
}
