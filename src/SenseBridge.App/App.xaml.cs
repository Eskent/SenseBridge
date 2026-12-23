using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SenseBridge.App.Localization;
using SenseBridge.App.Services;
using SenseBridge.App.Theme;
using SenseBridge.App.ViewModels;
using SenseBridge.App.Views;
using SenseBridge.Logging;
using SenseBridge.Recovery;
using SenseBridge.Settings;
using Serilog;

namespace SenseBridge.App;

/// <summary>
/// The window process. Devices, real-time work and the rollback journal live in SenseBridge.Host
/// (ARCHITECTURE.md "Two processes"); this process only draws and sends commands over the pipe.
/// </summary>
public partial class App : Application, IDisposable
{
    private const string AppName = "app";

    private SingleInstance? _instance;
    private IHost? _host;
    private HostClient? _client;
    private bool _hostGone;
    private bool _runStarted;
    private bool _reopening;
    private string[] _args = [];
    private DispatcherTimer? _contrastCheck;
    private bool _windowShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // The demo is an instance of its own (names, folders): decided before anything reads AppPaths.
        if (e.Args.Contains("--demo")) Environment.SetEnvironmentVariable(AppPaths.DemoVariable, "1");

        _instance = SingleInstance.TryAcquire();
        if (_instance is null)
        {
            SingleInstance.SignalFirstInstance();
            Shutdown();
            return;
        }

        AppLog.Initialize(AppName);
        CrashGuard.InstallGlobalHandlers();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        var windowCrashed = CrashGuard.BeginRun(AppName);
        _runStarted = true;

        _args = e.Args;
        // High contrast (SPEC §8.9): the tokens took the system colours as App.xaml loaded (HighContrastTokens).
        if (HighContrast.IsOn)
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(Wpf.Ui.Appearance.ApplicationTheme.HighContrast,
                Wpf.Ui.Controls.WindowBackdropType.None, updateAccent: false);
        else
            Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
                System.Windows.Media.Color.FromRgb(0x5B, 0x8C, 0xFF), Wpf.Ui.Appearance.ApplicationTheme.Dark);

        var settings = new SettingsStore(SettingsStore.DefaultDirectory);
        settings.Load();
        AppLog.Masker.Enabled = settings.Current.Privacy.MaskPersonalData;
        // Interface language before any window exists; --pseudo stretches every string to find clipped text.
        Loc.Instance.SetLanguage(e.Args.Contains("--pseudo") ? "pseudo" : settings.Current.Language);

        // "Run as administrator" was chosen: with those rights SenseBridge would trust files any program can write.
        if (Elevation.Current == ElevationKind.AskedFor)
        {
            Log.Warning("Started with administrator rights; asking to start normally");
            MessageBox.Show(Loc.T("App.RunNormally"), "SenseBridge", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        // Capture mode draws pictures of every page; only from the demo, so no real device data is in them.
        SenseBridge.Diagnostics.CaptureOptions? capture;
        try
        {
            capture = SenseBridge.Diagnostics.CaptureOptions.Parse(e.Args);
        }
        catch (FormatException ex)
        {
            Log.Error(ex, "Capture options do not parse");
            Shutdown(2);
            return;
        }
        if (capture is not null && !e.Args.Contains("--demo"))
        {
            Log.Error("--capture works only together with --demo");
            Shutdown(2);
            return;
        }

        _client = new HostClient();
        try
        {
            _client.ConnectOrLaunch(e.Args.Contains("--demo") ? ["--demo"] : []);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Cannot reach SenseBridge.Host");
            MessageBox.Show(Loc.F("App.HostFailed", ex.Message), "SenseBridge",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var startup = new StartupInfo
        {
            PreviousRunCrashed = windowCrashed || _client.HostCrashed,
            RolledBack = _client.RolledBack,
            DemoFile = _client.IsDemo ? "demo" : null,
            Capture = capture,
        };

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = e.Args, DisableDefaults = true });
        builder.Services.AddSerilog(Log.Logger, dispose: false);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(startup);
        builder.Services.AddSingleton(_client);
        builder.Services.AddSingleton<AccentService>();
        builder.Services.AddSingleton<ProfileLibrary>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<LightingViewModel>();
        builder.Services.AddSingleton<HapticsViewModel>();
        builder.Services.AddSingleton<TriggersViewModel>();
        builder.Services.AddSingleton<LabViewModel>();
        builder.Services.AddSingleton<HomeViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<VirtualDevicesViewModel>();
        builder.Services.AddSingleton<MappingViewModel>();
        builder.Services.AddSingleton<ProfilesViewModel>();
        builder.Services.AddSingleton<OnboardingViewModel>();
        builder.Services.AddSingleton<Func<NavItem, FrameworkElement>>(sp => item => item.Key switch
        {
            "home" => new HomePage(sp.GetRequiredService<HomeViewModel>()),
            "lighting" => new LightingPage(sp.GetRequiredService<LightingViewModel>()),
            "haptics" => new HapticsPage(sp.GetRequiredService<HapticsViewModel>()),
            "triggers" => new TriggersPage(sp.GetRequiredService<TriggersViewModel>()),
            "lab" => new LabPage(sp.GetRequiredService<LabViewModel>(), sp.GetRequiredService<ShellViewModel>()),
            "settings" => new SettingsPage(sp.GetRequiredService<SettingsViewModel>()),
            "virtual" => new VirtualDevicesPage(sp.GetRequiredService<VirtualDevicesViewModel>()),
            "mapping" => new MappingPage(sp.GetRequiredService<MappingViewModel>()),
            "profiles" => new ProfilesPage(sp.GetRequiredService<ProfilesViewModel>()),
            _ => new ComingSoonPage(item, sp.GetRequiredService<ShellViewModel>()),
        });
        builder.Services.AddSingleton<MainWindow>();
        _host = builder.Build();
        _host.Start();

        var shell = _host.Services.GetRequiredService<ShellViewModel>();
        var lighting = _host.Services.GetRequiredService<LightingViewModel>();
        var window = _host.Services.GetRequiredService<MainWindow>();
        // Accent (SPEC §8.4): the scene's main colour, or the live lightbar for rainbow and battery scenes.
        _host.Services.GetRequiredService<AccentService>().Start(window.Resources, () =>
        {
            if (shell.Session is not { } s) return null;
            if (lighting.KeyColor is { } key) return key;
            var o = s.GetOutput();
            return new SenseBridge.Theming.Rgb(o.LightbarR, o.LightbarG, o.LightbarB);
        });

        MainWindow = window;
        window.Show();
        _windowShown = true;
        if (capture is not null)
            _ = new CaptureRunner(window, shell, _host.Services.GetRequiredService<OnboardingViewModel>(), capture).RunAsync();
        else _ = _host.Services.GetRequiredService<SettingsViewModel>().CheckForUpdateAsync();
        _instance.Listen(() => Dispatcher.BeginInvoke(window.BringToFront));
        _client.ActivateRequested += () => Dispatcher.BeginInvoke(window.BringToFront);
        _client.Disconnected += () => Dispatcher.BeginInvoke(() =>
        {
            // The host exited (tray Exit): the window goes with it.
            _hostGone = true;
            window.Close();
        });
        // The host died without saying goodbye: the window stays, explains and starts a new one.
        _client.HostLost += () => Dispatcher.BeginInvoke(shell.OnHostLost);
        window.Closing += (_, _) =>
        {
            // A capture changes nothing: the demo's background process leaves with the window anyway.
            if (_hostGone || _reopening || capture is not null) return;
            if (!settings.Current.General.CloseToTray)
            {
                _client?.QuitHost();
            }
            else if (!settings.Current.General.TrayHintShown)
            {
                // The first time: the tray icon says SenseBridge keeps running, and where to exit.
                _client?.ShowTrayHint();
                settings.Update(s => s with { General = s.General with { TrayHintShown = true } });
            }
        };

        // Colours are fixed while the window is built, so switching high contrast (or its theme) reopens it.
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.HighContrast)) CheckContrastSoon();
        };
        HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)?.AddHook(WatchSystemColours);
    }

    private IntPtr WatchSystemColours(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SYSCOLORCHANGE = 0x0015;
        if (msg == WM_SYSCOLORCHANGE) CheckContrastSoon();
        return IntPtr.Zero;
    }

    /// <summary>Windows sends a burst of messages for one switch; check once they have settled.</summary>
    private void CheckContrastSoon()
    {
        if (_contrastCheck is null)
        {
            _contrastCheck = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(600) };
            _contrastCheck.Tick += (_, _) =>
            {
                _contrastCheck.Stop();
                if (!HighContrast.Changed() || _reopening) return;
                Log.Information("High contrast changed; reopening the window");
                _reopening = true;
                Shutdown();
            };
        }
        _contrastCheck.Stop();
        _contrastCheck.Start();
    }

    /// <summary>
    /// Starts a new window process once this one has let go of the host's pipe and the single-instance mutex. The
    /// host keeps running, so the controller and its lighting do not notice.
    /// </summary>
    private void StartAgain()
    {
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var arg in _args) start.ArgumentList.Add(arg);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not reopen the window");
        }
    }

    private readonly ErrorThrottle _errors = new(() => Environment.TickCount64);

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        // One box at a time, the same error at most once in 10 s: a fault in a frame handler would stack dozens.
        if (!_errors.ShouldShow(ErrorThrottle.KeyOf(e.Exception)))
        {
            Log.Error(e.Exception, "Window error (already shown)");
            return;
        }
        var report = CrashGuard.WriteCrashReport(e.Exception, "Dispatcher");
        try
        {
            MessageBox.Show(
                report is null ? Loc.F("App.CrashNoReport", e.Exception.Message) : Loc.F("App.Crash", e.Exception.Message, AppLog.Masker.Mask(report)),
                "SenseBridge", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _errors.Closed();
        }
        // A crash before the window showed leaves nothing to run: quit instead of staying alive without a window.
        if (!_windowShown) Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            // Only what the window created: asking for a service here would build it, and after a startup crash
            // building it may fail again.
            if (_windowShown)
            {
                _host.Services.GetService<LightingViewModel>()?.Dispose(); // saves a pending lighting change
                _host.Services.GetService<LabViewModel>()?.Dispose();
                _host.Services.GetService<ShellViewModel>()?.Dispose();
                _host.Services.GetService<AccentService>()?.Dispose();
            }
            _host.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            _host.Dispose();
        }
        if (_runStarted)
        {
            // Also on early exits (e.g. the host could not start): this was not a crash.
            CrashGuard.EndRun(AppName);
            Log.Information("Window closed (exit code {Code})", e.ApplicationExitCode);
            Log.CloseAndFlush();
        }
        Dispose();
        if (_reopening) StartAgain();
        base.OnExit(e);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _client = null;
        _instance?.Dispose();
        _instance = null;
        GC.SuppressFinalize(this);
    }
}
