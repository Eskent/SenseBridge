using System.Diagnostics;
using SenseBridge.Host;
using SenseBridge.Logging;
using SenseBridge.Recovery;
using SenseBridge.Settings;
using Serilog;

// SenseBridge.Host: background process with the tray icon. Started by the window (or by Windows at sign-in later).
// One per Windows user; a second start just exits (the window connects to the running one).
using var mutex = new Mutex(initiallyOwned: true, $@"Local\SenseBridge.Host.{SenseBridge.AppPaths.InstanceName}", out var first);
if (!first) return 0;

AppLog.Initialize("host");
CrashGuard.InstallGlobalHandlers();
var crashed = CrashGuard.BeginRun("host");

var settings = new SettingsStore(SettingsStore.DefaultDirectory);
settings.Load();
AppLog.Masker.Enabled = settings.Current.Privacy.MaskPersonalData;

var journal = new SystemJournal();
var rolledBack = crashed ? journal.RevertAll("previous host run did not exit cleanly").Reverted : 0;

var demo = DemoFile(args);
ApplicationConfiguration.Initialize();
Application.ThreadException += (_, e) => CrashGuard.WriteCrashReport(e.Exception, "Host UI thread");

var host = new HostService(settings, journal, demo, crashed, rolledBack);
try
{
    host.Start();
    using var tray = new TrayContext(host, demo);
    Application.Run(tray);
}
finally
{
    host.Dispose();
    journal.RevertAll("host exit");
    CrashGuard.EndRun("host");
    Log.Information("Host exit");
    Log.CloseAndFlush();
}
return 0;

static string? DemoFile(string[] args)
{
    var i = Array.IndexOf(args, "--demo");
    if (i < 0) return null;
    if (i + 1 < args.Length && File.Exists(args[i + 1])) return Path.GetFullPath(args[i + 1]);
    return Path.Combine(AppContext.BaseDirectory, "demo", "dualsense-usb-demo.txt");
}

namespace SenseBridge.Host
{
    /// <summary>Tray icon and its menu (SPEC §9.4). Lives on the WinForms message loop thread.</summary>
    internal sealed class TrayContext : ApplicationContext
    {
        private readonly HostService _host;
        private readonly string? _demo;
        private readonly NotifyIcon _icon;
        private readonly SynchronizationContext _ui;
        private readonly System.Windows.Forms.Timer _stateTimer = new() { Interval = 2000 };
        private readonly Dictionary<string, Icon> _icons = [];
        private string? _iconKey;

        public TrayContext(HostService host, string? demo)
        {
            _host = host;
            _demo = demo;
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open SenseBridge", null, (_, _) => OpenWindow());
            menu.Items.Add("Panic restore", null, (_, _) => PanicRestore());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => ExitThread());

            _icon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "SenseBridge",
                ContextMenuStrip = menu,
                Visible = true,
            };
            _icon.DoubleClick += (_, _) => OpenWindow();
            _host.QuitRequested += () => _ui.Post(_ => ExitThread(), null);
            _stateTimer.Tick += (_, _) => UpdateState();
            _stateTimer.Start();
            UpdateState();
        }

        /// <summary>
        /// Tray icon per state (SPEC §9.4): none / USB / Bluetooth, with a red badge at ≤ 15 % battery.
        /// Light or dark variant follows the taskbar colour. Virtual DualSense badge arrives with Phase 4.
        /// </summary>
        private void UpdateState()
        {
            var sessions = _host.Sessions;
            string state;
            var tip = "SenseBridge";
            if (sessions.Count == 0)
            {
                state = "none";
                tip += " · no controller";
            }
            else
            {
                var bluetooth = sessions.Any(s => s.Transport == Protocol.Transport.Bluetooth);
                var states = sessions.Select(s => s.GetState()).ToList();
                var low = states.Any(st => st.Charging == Protocol.ChargingState.Discharging && st.BatteryPercent <= 15);
                state = (bluetooth ? "bt" : "usb") + (low ? "-low" : "");
                var first = sessions[0];
                tip += $" · {first.Kind} · {(first.Transport == Protocol.Transport.Usb ? "USB" : "Bluetooth")} · {states[0].BatteryPercent}%";
            }
            if (_demo is not null) tip += " (demo)";

            var key = $"{state}-{(TaskbarIsLight() ? "light" : "dark")}";
            if (key != _iconKey)
            {
                _iconKey = key;
                _icon.Icon = TrayIcon(key);
            }
            // NotifyIcon.Text is limited to 127 characters.
            _icon.Text = tip.Length > 127 ? tip[..127] : tip;
        }

        private Icon TrayIcon(string key)
        {
            if (_icons.TryGetValue(key, out var cached)) return cached;
            var path = Path.Combine(AppContext.BaseDirectory, "tray", $"tray-{key}.ico");
            var icon = File.Exists(path) ? new Icon(path, SystemInformation.SmallIconSize) : SystemIcons.Application;
            _icons[key] = icon;
            return icon;
        }

        /// <summary>Taskbar colour from the user's theme (read-only registry query).</summary>
        private static bool TaskbarIsLight()
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }

        private void OpenWindow()
        {
            if (_host.ActivateClient()) return;
            var app = Path.Combine(AppContext.BaseDirectory, "SenseBridge.App.exe");
            if (!File.Exists(app))
            {
                _icon.ShowBalloonTip(4000, "SenseBridge", "The window app was not found next to the host.", ToolTipIcon.Warning);
                return;
            }
            Process.Start(new ProcessStartInfo(app) { UseShellExecute = false, Arguments = _demo is null ? "" : "--demo" });
        }

        private void PanicRestore()
        {
            var (reverted, failed) = _host.PanicRestore();
            _icon.ShowBalloonTip(4000, "SenseBridge",
                failed == 0 ? $"Restored. {reverted} system change(s) undone." : $"{failed} change(s) could not be undone. See the log.",
                failed == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }

        protected override void ExitThreadCore()
        {
            _icon.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stateTimer.Dispose();
                _icon.Dispose();
                foreach (var icon in _icons.Values) icon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
