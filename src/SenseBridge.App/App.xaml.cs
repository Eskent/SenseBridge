using System.Windows;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            System.Windows.Media.Color.FromRgb(0x5B, 0x8C, 0xFF), Wpf.Ui.Appearance.ApplicationTheme.Dark);

        var settings = new SettingsStore(SettingsStore.DefaultDirectory);
        settings.Load();
        AppLog.Masker.Enabled = settings.Current.Privacy.MaskPersonalData;
        // Interface language before any window exists; --pseudo stretches every string to find clipped text.
        Loc.Instance.SetLanguage(e.Args.Contains("--pseudo") ? "pseudo" : settings.Current.Language);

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
        };

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = e.Args, DisableDefaults = true });
        builder.Services.AddSerilog(Log.Logger, dispose: false);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(startup);
        builder.Services.AddSingleton(_client);
        builder.Services.AddSingleton<AccentService>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<LightingViewModel>();
        builder.Services.AddSingleton<LabViewModel>();
        builder.Services.AddSingleton<HomeViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<OnboardingViewModel>();
        builder.Services.AddSingleton<Func<NavItem, FrameworkElement>>(sp => item => item.Key switch
        {
            "home" => new HomePage(sp.GetRequiredService<HomeViewModel>()),
            "lighting" => new LightingPage(sp.GetRequiredService<LightingViewModel>()),
            "lab" => new LabPage(sp.GetRequiredService<LabViewModel>(), sp.GetRequiredService<ShellViewModel>()),
            "settings" => new SettingsPage(sp.GetRequiredService<SettingsViewModel>()),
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
        _instance.Listen(() => Dispatcher.BeginInvoke(window.BringToFront));
        _client.ActivateRequested += () => Dispatcher.BeginInvoke(window.BringToFront);
        _client.Disconnected += () => Dispatcher.BeginInvoke(() =>
        {
            // The host exited (tray Exit) or crashed: the window has nothing left to show.
            _hostGone = true;
            window.Close();
        });
        window.Closing += (_, _) =>
        {
            if (!_hostGone && !settings.Current.General.CloseToTray) _client.QuitHost();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var report = CrashGuard.WriteCrashReport(e.Exception, "Dispatcher");
        MessageBox.Show(
            report is null ? Loc.F("App.CrashNoReport", e.Exception.Message) : Loc.F("App.Crash", e.Exception.Message, AppLog.Masker.Mask(report)),
            "SenseBridge", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            _host.Services.GetService<LightingViewModel>()?.Dispose(); // saves a pending lighting change
            _host.Services.GetService<LabViewModel>()?.Dispose();
            _host.Services.GetService<ShellViewModel>()?.Dispose();
            _host.Services.GetService<AccentService>()?.Dispose();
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
