using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using SenseBridge.App.Services;
using SenseBridge.App.Theme;
using SenseBridge.App.ViewModels;
using SenseBridge.App.Views;
using SenseBridge.Diagnostics;
using SenseBridge.Settings;
using Wpf.Ui.Controls;

namespace SenseBridge.App;

/// <summary>
/// The window: header, navigation and the page host. One render loop on <see cref="CompositionTarget.Rendering"/>,
/// capped at 60 Hz and running only while the window is visible, hands the visible page a snapshot of the selected
/// controller once per frame (SPEC §7.2). Page changes and the navigation indicator animate per SPEC §8.6.
/// </summary>
public partial class MainWindow : FluentWindow, IDisposable
{
    private static readonly long MinFrameTicks = Stopwatch.Frequency / 60;
    private static readonly Duration PageOut = TimeSpan.FromMilliseconds(100);
    private static readonly Duration PageIn = TimeSpan.FromMilliseconds(220);
    private static readonly Duration IndicatorMove = TimeSpan.FromMilliseconds(260);

    private readonly ShellViewModel _shell;
    private readonly SettingsStore _settings;
    private readonly StartupInfo _startup;
    private readonly HostClient _hostClient;
    private readonly SettingsViewModel _settingsVm;
    private readonly OnboardingViewModel _onboarding;
    private readonly Dictionary<string, FrameworkElement> _pages = [];
    private readonly Func<NavItem, FrameworkElement> _createPage;
    private readonly ProcessMetrics _metrics = new();
    private readonly LatencyHistogram _frameInterval = new();
    private readonly LatencyHistogram _frameWork = new();
    private readonly long _opened = Stopwatch.GetTimestamp();
    private HostPerfSample? _hostPerf;
    private FrameworkElement? _page;

    // The page a switch is heading to: during the fade-out _page is still the old one, and a quick A → B → A must land on A.
    private FrameworkElement? _target;
    private readonly GamepadNavigator _navigator;
    private long _lastNavFrame;
    private bool _renderingHooked;
    private TimeSpan _lastRenderTime;
    private long _lastFrame;
    private int _lastStateVersion = -1;
    private int _lastOutputVersion = -1;
    private int _framesThisSecond;
    private double _fps;
    private long _secondStart = Stopwatch.GetTimestamp();
    private bool _probeOn;
    private bool _firstFrame = true;

    public MainWindow(ShellViewModel shell, SettingsViewModel settingsVm, OnboardingViewModel onboarding, SettingsStore settings,
        StartupInfo startup, HostClient hostClient, Func<NavItem, FrameworkElement> createPage)
    {
        _shell = shell;
        _settingsVm = settingsVm;
        _onboarding = onboarding;
        _settings = settings;
        _startup = startup;
        _hostClient = hostClient;
        _createPage = createPage;
        hostClient.HostPerf += p => _hostPerf = p;
        _navigator = new GamepadNavigator(this, shell, hostClient, settings, () => _page is null ? null : FindScroller(_page));
        InitializeComponent();
        // High contrast draws on a solid system colour. Set before the window handle exists: WPF-UI only applies it then.
        if (HighContrast.IsOn) WindowBackdropType = WindowBackdropType.None;
        DataContext = shell;
        Onboarding.DataContext = onboarding;
        if (startup.Capture is not null)
        {
            // Capture mode: off the screen, never activated, not on the taskbar (the pictures come from CaptureRunner).
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Top = -32000;
        }

        shell.AskSavePath = AskSavePath;
        shell.Reveal = Reveal;
        shell.PerfSnapshot = PerfSnapshotText;
        shell.Navigated += item => ShowPage(item, animate: true);
        shell.SessionChanged += OnSessionChanged;
        shell.PropertyChanged += OnShellPropertyChanged;
        settingsVm.AppearanceChanged += ApplyAppearance;
        settingsVm.OverlayChanged += SetOverlay;
        settingsVm.OnboardingRequested += () => onboarding.Open();
        onboarding.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnboardingViewModel.IsOpen)) Onboarding.Visibility = onboarding.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        };

        // Whole on the screen at any scale, where it was last time (SourceInitialized: placed before it shows).
        var usual = new Size(Width, Height);
        SourceInitialized += (_, _) =>
        {
            if (_startup.Capture is null) Services.WindowPlacement.Restore(this, settings.Current, usual);
            else Left = Top = -32000;
        };
        Closing += (_, _) =>
        {
            if (_startup.Capture is null && Services.WindowPlacement.Read(this) is { } placement) settings.Update(s => s with { Window = placement });
        };

        IsVisibleChanged += (_, _) => UpdateRenderingHook();
        StateChanged += (_, _) =>
        {
            UpdateRenderingHook();
            _shell.IsWindowMinimized = WindowState == WindowState.Minimized;
        };
        Loaded += (_, _) =>
        {
            ApplyAppearance();
            if (shell.CurrentPage is { } page) ShowPage(page, animate: false);
            UpdateRenderingHook();
            if (_startup.Capture is not null) return;
            if (_settings.Current.Developer.PerformanceOverlay) SetOverlay(true);
            if (!_settings.Current.General.OnboardingDone) onboarding.Open();
        };
        SizeChanged += (_, _) => MoveIndicator(animate: false);
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += (_, _) => Dispose();
    }

    /// <summary>What capture mode draws: the window's whole content.</summary>
    internal FrameworkElement CaptureRoot => Root;

    /// <summary>The first-run tour, which lies over the page.</summary>
    internal FrameworkElement CaptureTour => Onboarding;

    /// <summary>The current page's scroll area, for capturing a long page in parts.</summary>
    internal ScrollViewer? CaptureScroller => _page is null ? null : FindScroller(_page);

    /// <summary>A picture gets the solid window colour: Mica is drawn by Windows behind the window, not by it.</summary>
    internal void PrepareCapture() => Root.Background = (Brush)FindResource("Brush.Bg.Base");

    /// <summary>Brings the window to the front (second app start, tray "Open").</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private bool ReduceMotion => _settings.Current.Appearance.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    // ── Pages ──────────────────────────────────────────────────────────────

    private void ShowPage(NavItem item, bool animate)
    {
        if (!_pages.TryGetValue(item.Key, out var page))
        {
            page = _createPage(item);
            _pages[item.Key] = page;
            if (page is ILivePage live)
            {
                live.ApplyAppearance(_settings.Current.Appearance, ReduceMotion);
                live.OnSessionChanged(_shell.Session);
            }
        }
        if (ReferenceEquals(page, _target ?? _page)) return;
        _target = page;
        _lastStateVersion = _lastOutputVersion = -1;
        MoveIndicator(animate);

        if (!animate || ReduceMotion || _page is null || ReferenceEquals(page, _page))
        {
            // Back to the page still on screen (A → B → A within the fade): stop the fade and keep it.
            PageHost.BeginAnimation(OpacityProperty, null);
            PageMove.BeginAnimation(TranslateTransform.YProperty, null);
            PageHost.Opacity = 1;
            PageMove.Y = 0;
            _page = page;
            PageHost.Content = page;
            return;
        }

        // Old page fades out in 100 ms; the new one fades in and rises 12 px in 220 ms (SPEC §8.6).
        var fadeOut = new DoubleAnimation(0, PageOut) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fadeOut.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_target, page)) return; // a newer switch took over
            _page = page;
            // The fading page took the "changed" flags meanwhile: a steady light would never reach this one.
            _lastStateVersion = _lastOutputVersion = -1;
            PageHost.Content = page;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, PageIn) { EasingFunction = ease });
            PageMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, PageIn) { EasingFunction = ease });
        };
        PageHost.BeginAnimation(OpacityProperty, fadeOut);
    }

    /// <summary>Slides the 3 px accent indicator to the selected navigation item (260 ms, SPEC §8.6).</summary>
    private void MoveIndicator(bool animate)
    {
        var target = SelectedNavElement();
        if (target is null || !target.IsVisible)
        {
            NavIndicator.Opacity = 0;
            return;
        }
        var y = target.TranslatePoint(new Point(0, (target.ActualHeight - NavIndicator.Height) / 2), IndicatorLayer).Y;
        NavIndicator.Opacity = 1;
        if (!animate || ReduceMotion)
        {
            NavIndicatorMove.BeginAnimation(TranslateTransform.YProperty, null);
            NavIndicatorMove.Y = y;
            return;
        }
        NavIndicatorMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, IndicatorMove)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private FrameworkElement? SelectedNavElement()
    {
        if (_shell.CurrentPage == _shell.SettingsItem) return SettingsNav;
        var index = _shell.NavItems.ToList().IndexOf(_shell.CurrentPage!);
        if (index < 0) return null;
        return NavList.ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter cp && VisualTreeHelper.GetChildrenCount(cp) > 0
            ? VisualTreeHelper.GetChild(cp, 0) as FrameworkElement
            : null;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.IsNavCollapsed))
        {
            NavColumn.Width = new GridLength(_shell.IsNavCollapsed ? 68 : 232);
            Dispatcher.BeginInvoke(() => MoveIndicator(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void OnSessionChanged()
    {
        _lastStateVersion = _lastOutputVersion = -1;
        foreach (var p in _pages.Values)
            if (p is ILivePage live) live.OnSessionChanged(_shell.Session);
    }

    private void DeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shell.HasSeveralDevices) return; // the popup opens
        DeviceButton.IsChecked = false;
        _shell.Navigate("home");
    }

    private void DeviceItem_Click(object sender, RoutedEventArgs e) => DeviceButton.IsChecked = false;

    private void ProfileItem_Click(object sender, RoutedEventArgs e) => ProfileButton.IsChecked = false;

    private void ManageProfiles_Click(object sender, RoutedEventArgs e)
    {
        ProfileButton.IsChecked = false;
        _shell.Navigate("profiles");
    }

    /// <summary>Navigates when an item gets checked: by click, keyboard or UI Automation (screen readers select, they do not click).</summary>
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NavItem item }) _shell.Navigate(item.Key);
    }

    // ── Appearance (SPEC §8.2 item 1, §8.6, §8.7) ─────────────────────────

    private void ApplyAppearance()
    {
        var a = _settings.Current.Appearance;
        Motion.Reduce = ReduceMotion;
        // Mica stays on; "transparency off" covers it with the solid base colour. Switching WindowBackdropType on a
        // live window makes WPF-UI rebuild its window chrome, which throws (blank page and a crash report).
        var transparent = a.Transparency && WindowsTransparencyOn() && !HighContrast.IsOn;
        Root.Background = (Brush)FindResource(transparent ? "Brush.Window" : "Brush.Bg.Base");
        foreach (var p in _pages.Values)
            if (p is ILivePage live) live.ApplyAppearance(a, ReduceMotion);
    }

    /// <summary>Windows "Transparency effects" (read only).</summary>
    private static bool WindowsTransparencyOn()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("EnableTransparency") is not int v || v != 0;
    }

    private void Toast_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!Toast.IsVisible || ReduceMotion) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ToastMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(24, 0, PageIn) { EasingFunction = ease });
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, PageIn) { EasingFunction = ease });
    }

    // ── Render loop ────────────────────────────────────────────────────────

    private void UpdateRenderingHook()
    {
        var shown = IsVisible && WindowState != WindowState.Minimized;
        if (shown) HookRendering();
        else UnhookRendering();
        // Nothing is drawn while minimised: the host can stop sending live state meanwhile.
        if (_startup.Capture is null) _hostClient.SetWindowShown(shown);
    }

    private void HookRendering()
    {
        if (_renderingHooked) return;
        CompositionTarget.Rendering += OnRendering;
        _renderingHooked = true;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked) return;
        CompositionTarget.Rendering -= OnRendering;
        _renderingHooked = false;
        _lastRenderTime = default;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        // Rendering can fire more than once per frame; RenderingTime identifies the frame.
        var renderTime = ((RenderingEventArgs)e).RenderingTime;
        if (renderTime == _lastRenderTime) return;
        if (_lastRenderTime != default)
            _frameInterval.RecordMilliseconds((renderTime - _lastRenderTime).TotalMilliseconds);
        _lastRenderTime = renderTime;

        if (_firstFrame)
        {
            _firstFrame = false;
            _startup.ColdStartMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
            Serilog.Log.Information("Cold start to first frame: {Ms:0} ms", _startup.ColdStartMs);
        }

        var now = Stopwatch.GetTimestamp();
        _framesThisSecond++;
        if (now - _secondStart >= Stopwatch.Frequency)
        {
            _fps = _framesThisSecond * (double)Stopwatch.Frequency / (now - _secondStart);
            _framesThisSecond = 0;
            _secondStart = now;
            if (PerfOverlay.Visibility == Visibility.Visible) UpdateOverlay();
        }

        // The controller drives the window when gamepad control is on (SPEC §8.10), on every page.
        if (now - _lastNavFrame >= MinFrameTicks)
        {
            _lastNavFrame = now;
            _navigator.OnFrame(_shell.Session);
        }

        // Live drawing is capped at 60 Hz: smooth to the eye, half the CPU of a 144 Hz monitor (SPEC §7.1).
        if (now - _lastFrame < MinFrameTicks || _page is not ILivePage live) return;
        _lastFrame = now;

        var session = _shell.Session;
        var seconds = (now - _opened) / (double)Stopwatch.Frequency;
        if (session is null)
        {
            live.OnFrame(new LiveFrame(null, seconds, false, false, default, default));
        }
        else
        {
            var stateVersion = session.StateVersion;
            var outputVersion = session.OutputVersion;
            var stateChanged = stateVersion != _lastStateVersion;
            var outputChanged = outputVersion != _lastOutputVersion;
            _lastStateVersion = stateVersion;
            _lastOutputVersion = outputVersion;
            live.OnFrame(new LiveFrame(session, seconds, stateChanged, outputChanged, session.GetState(), session.GetOutput()));
        }
        _frameWork.RecordTicks(Stopwatch.GetTimestamp() - now);
    }

    /// <summary>The page's own scroll area, for the right stick.</summary>
    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        if (root is ScrollViewer found) return found;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroller(VisualTreeHelper.GetChild(root, i)) is { } inner) return inner;
        return null;
    }

    // ── Performance overlay (Ctrl+Shift+P) ─────────────────────────────────

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.P && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            var on = PerfOverlay.Visibility != Visibility.Visible;
            SetOverlay(on);
            _settingsVm.SyncOverlay(on);
            _settings.Update(s => s with { Developer = s.Developer with { PerformanceOverlay = on } });
            e.Handled = true;
        }
    }

    private void SetOverlay(bool on)
    {
        PerfOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        // The real-time probe (10.67 ms, the haptics cadence) runs in SenseBridge.Host, where haptics will live.
        if (on != _probeOn)
        {
            _probeOn = on;
            _hostClient.SetPerfProbe(on);
            if (!on) _hostPerf = null;
        }
        _frameInterval.Reset();
        _frameWork.Reset();
        if (on) UpdateOverlay();
    }

    private void UpdateOverlay() => PerfText.Text = PerfSnapshotText();

    private string PerfSnapshotText()
    {
        var c = CultureInfo.InvariantCulture;
        var p = _metrics.Sample();
        var fi = _frameInterval.Snapshot();
        var fw = _frameWork.Snapshot();
        var sb = new StringBuilder();
        sb.AppendLine(c, $"UI       {_fps,5:0} fps   frame interval p50 {fi.P50Ms,5:0.0}  p99 {fi.P99Ms,5:0.0}  max {fi.MaxMs,5:0.0} ms");
        sb.AppendLine(c, $"         our work per frame p99 {fw.P99Ms:0.00} ms  max {fw.MaxMs:0.00} ms");
        sb.AppendLine(c, $"Process  CPU {p.CpuPercent,5:0.00} %   RAM {p.WorkingSetMb:0} MB (managed {p.ManagedHeapMb:0.0})");
        sb.AppendLine(c, $"GC       {p.Gen0}/{p.Gen1}/{p.Gen2}   pause total {p.TotalGcPauseMs:0.0} ms   alloc {p.AllocatedMbPerSecond:0.00} MB/s");
        var s = _shell.Session;
        if (s is not null)
        {
            var st = s.Stats;
            sb.AppendLine(c, $"Input    {st.Input.Hz:0} Hz   report→state p99 {st.Processing.P99Ms * 1000:0.0} µs   reader alloc {st.ReaderAllocatedBytes} B");
        }
        var pipe = _hostClient.PipeLatency.Snapshot();
        sb.AppendLine(c, $"Pipe     host→window p50 {pipe.P50Ms:0.00}  p99 {pipe.P99Ms:0.00}  max {pipe.MaxMs:0.00} ms");
        if (_hostPerf is { } hp)
        {
            var h = hp.Process;
            sb.AppendLine(c, $"Host     CPU {h.CpuPercent,5:0.00} %   RAM {h.WorkingSetMb:0} MB   GC {h.Gen0}/{h.Gen1}/{h.Gen2}   alloc {h.AllocatedMbPerSecond:0.00} MB/s");
            if (hp.ProbeOn)
                sb.AppendLine(c, $"RT probe 10.67 ms in host  late p50 {hp.ProbeLateness.P50Ms:0.00}  p99 {hp.ProbeLateness.P99Ms:0.00}  max {hp.ProbeLateness.MaxMs:0.00} ms");
        }
        if (_startup.ColdStartMs is { } cold) sb.Append(c, $"Start    {cold:0} ms to first frame");
        return sb.ToString().TrimEnd();
    }

    // ── View services for the view models ──────────────────────────────────

    private string? AskSavePath(string defaultName)
    {
        var dialog = new SaveFileDialog
        {
            FileName = defaultName,
            Filter = "Zip archive (*.zip)|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private static void Reveal(string path)
    {
        var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
        // Windows' own Explorer, by its full path: never an explorer.exe from the current folder.
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        Process.Start(new ProcessStartInfo(explorer, args) { UseShellExecute = false });
    }

    public void Dispose()
    {
        UnhookRendering();
        if (_probeOn) _hostClient.SetPerfProbe(false);
        GC.SuppressFinalize(this);
    }
}
