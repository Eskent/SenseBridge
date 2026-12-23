using System.Diagnostics;
using SenseBridge.Host;
using SenseBridge.Logging;
using SenseBridge.Recovery;
using SenseBridge.Settings;
using SenseBridge.Virtual;
using Serilog;

// SenseBridge.Host: background process with the tray icon. Started by the window (or by Windows at sign-in later).
// One per Windows user; a second start just exits (the window connects to the running one).
// The same exe runs the guard that undoes the host's changes if it dies (see Guard).
if (args.Length > 0 && args[0] is "--guard" or "--guard-launch") return SenseBridge.Host.Guard.Run(args);
if (args.Length > 0 && args[0] == "--panic-restore") return SenseBridge.Host.PanicRestoreCommand.Run();
// The demo is an instance of its own (names, folders): decided before anything reads AppPaths.
if (args.Contains("--demo")) Environment.SetEnvironmentVariable(SenseBridge.AppPaths.DemoVariable, "1");

Mutex mutex;
bool first;
try
{
    mutex = new Mutex(initiallyOwned: true, SenseBridge.AppPaths.HostMutexName, out first);
}
catch (UnauthorizedAccessException)
{
    return 0; // a host started with administrator rights holds it
}
using var hostMutex = mutex;
if (!first) return 0;

AppLog.Initialize("host");
if (SenseBridge.Elevation.Current == SenseBridge.ElevationKind.AskedFor)
{
    // The window says why; started by hand, the host just does not run with rights the window refuses.
    Log.Warning("Started with administrator rights; not running");
    Console.Error.WriteLine("SenseBridge does not run with \"Run as administrator\". Start it normally.");
    return 3;
}
CrashGuard.InstallGlobalHandlers();
var crashed = CrashGuard.BeginRun("host");
// A guard from a host that just died may still be undoing its changes: let it finish first.
SenseBridge.Host.Guard.WaitForPrevious(TimeSpan.FromSeconds(15));

var settings = new SettingsStore(SettingsStore.DefaultDirectory);
settings.Load();
AppLog.Masker.Enabled = settings.Current.Privacy.MaskPersonalData;
HostText.SetLanguage(settings.Current.Language);

var journal = new SystemJournal();
// Handlers before any revert: leftovers from a crash (here, or of `sensebridge emulate`) are undone at start.
var hidHide = new SenseBridge.Virtual.HidHideService(new SenseBridge.Virtual.HidHideDriver(), journal);
journal.RegisterHandler(hidHide);
var microphone = new SenseBridge.Audio.MicrophoneMute(new SenseBridge.Audio.WindowsMicrophones(), journal);
journal.RegisterHandler(microphone);
// The last chance after a crash: HidHide's lists and the microphone come back before the process is gone.
CrashGuard.Fatal += () => journal.RevertAll("the host crashed");
var rolledBack = crashed || journal.Entries.Count > 0
    ? journal.RevertAll(crashed ? "previous host run did not exit cleanly" : "changes left from another run").Reverted
    : 0;

var demo = DemoFile(args);
ApplicationConfiguration.Initialize();
Application.ThreadException += (_, e) => CrashGuard.WriteCrashReport(e.Exception, "Host UI thread");

// Lighting moved from settings into profiles (Phase 4): the default profile starts with the old lighting.
var profiles = new SenseBridge.Profiles.ProfileStore(settings.ProfilesDirectory);
profiles.EnsureDefault(settings.Current.Lighting);

var host = new HostService(settings, profiles, journal, hidHide, microphone, demo, crashed, rolledBack);
try
{
    host.Start();
    using var tray = new TrayContext(host, demo);
    // Pictures of the tray menu for checks and documentation, demo only: nothing is shown on screen.
    if (demo is not null && Array.IndexOf(args, "--capture-tray") is var at and >= 0 && at + 1 < args.Length)
        tray.CaptureMenu(Path.GetFullPath(args[at + 1]));
    // Sign-out, restart, shutdown: undo everything while Windows waits for this window.
    using var session = new SenseBridge.Host.SessionWatcher(new SessionEnd(journal), () => CrashGuard.EndRun("host"),
        hasScreen => { if (hasScreen) host.AttachToSession(); else host.DetachFromSession(); });
    Application.Run(tray);
}
finally
{
    // Each step on its own: one that fails must never skip the rollback after it.
    Step("services", host.Dispose);
    Step("journal", () => journal.RevertAll("host exit"));
    Step("run marker", () => CrashGuard.EndRun("host"));
    Log.Information("Host exit");
    Log.CloseAndFlush();
}
return 0;

static void Step(string name, Action step)
{
    try
    {
        step();
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Exit step {Step} failed", name);
    }
}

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
        private readonly ToolStripItem _open, _panic, _exit;
        private readonly ToolStripMenuItem _controller, _gamesSee, _profile, _mic;

        public TrayContext(HostService host, string? demo)
        {
            _host = host;
            _demo = demo;
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            var menu = new ContextMenuStrip();
            _controller = new ToolStripMenuItem { Enabled = false };
            _gamesSee = new ToolStripMenuItem();
            _profile = new ToolStripMenuItem();
            _mic = new ToolStripMenuItem();
            _mic.Click += (_, _) => _host.ToggleMic();
            menu.Items.AddRange([_controller, new ToolStripSeparator(), _gamesSee, _profile, _mic, new ToolStripSeparator()]);
            // Built when it opens: nothing to keep up to date while nobody looks.
            menu.Opening += (_, _) => FillMenu();
            _open = menu.Items.Add("", null, (_, _) => OpenWindow());
            _panic = menu.Items.Add("", null, (_, _) => PanicRestore());
            menu.Items.Add(new ToolStripSeparator());
            _exit = menu.Items.Add("", null, (_, _) => ExitThread());
            ApplyLanguage();

            _icon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "SenseBridge",
                ContextMenuStrip = menu,
                Visible = true,
            };
            _icon.DoubleClick += (_, _) => OpenWindow();
            _host.QuitRequested += () => _ui.Post(_ => ExitThread(), null);
            _host.PipeNameTaken += () => _ui.Post(_ => ShowPipeNameTaken(), null);
            _ui.Post(_ => ShowPipeNameTaken(), null); // found taken before the tray listened
            _host.TrayHintRequested += () => _ui.Post(_ => _icon.ShowBalloonTip(6000, HostText.T("Tray.StillRunningTitle"),
                HostText.T("Tray.StillRunningText"), ToolTipIcon.Info), null);
            if (_host.QuitPending) _ui.Post(_ => ExitThread(), null); // asked before the tray listened
            _host.SettingsReloaded += () => _ui.Post(_ =>
            {
                ApplyLanguage();
                UpdateState();
            }, null);
            // The battery changes slowly and only with a controller: no ticking without one.
            _stateTimer.Tick += (_, _) => UpdateState();
            _host.ControllersChanged += () => _ui.Post(_ => UpdateState(), null);
            _host.EmulationFailed += () => _ui.Post(_ =>
            {
                if (_host.CurrentSettings.Notifications.EmulationFailed)
                    Notify(HostText.T("Notify.EmulationTitle"), HostText.T("Notify.EmulationText"), ToolTipIcon.Warning);
            }, null);
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
            UpdateState();
        }

        /// <summary>
        /// Tray icon per state (SPEC §9.4): none / USB / Bluetooth, with a red badge at ≤ 15 % battery.
        /// Light or dark variant follows the taskbar colour. Virtual DualSense badge arrives with Phase 4.
        /// </summary>
        private void ShowPipeNameTaken()
        {
            if (_host.ClaimPipeNameTaken())
                _icon.ShowBalloonTip(8000, HostText.T("Tray.PipeTakenTitle"), HostText.T("Tray.PipeTakenText"), ToolTipIcon.Warning);
        }

        private readonly SenseBridge.Diagnostics.NotificationWatch _watch = new();
        private int _stateTicks;
        private int _scanning;
        private readonly List<(string Title, string Text, ToolTipIcon Icon)> _waiting = [];

        /// <summary>
        /// A notification from the tray icon. While a game runs full screen or Windows' quiet time is on it waits (the
        /// newest of each kind) and shows on a later state tick.
        /// </summary>
        private void Notify(string title, string text, ToolTipIcon icon)
        {
            Log.Information("Tray notification due: {Title}", title);
            _waiting.RemoveAll(n => n.Title == title);
            _waiting.Add((title, text, icon));
            ShowWaiting();
        }

        private void ShowWaiting()
        {
            if (_waiting.Count == 0 || SenseBridge.Diagnostics.NotificationWatch.UserBusy()) return;
            // Windows shows one balloon at a time; several waiting ones become one.
            var (title, text, icon) = _waiting[^1];
            if (_waiting.Count > 1) text = string.Join("\n", _waiting.Select(n => n.Title));
            if (_waiting.Count > 1) title = HostText.T("Notify.SeveralTitle");
            Log.Information("Tray notification shown: {Title} ({Count} waiting)", title, _waiting.Count);
            _waiting.Clear();
            _icon.ShowBalloonTip(6000, title, text, icon);
        }

        /// <summary>Low battery (also with the window open) and, once a minute without a window, other gamepad programs.</summary>
        private void CheckNotifications(IReadOnlyList<SenseBridge.Devices.ControllerSession> sessions)
        {
            var notifications = _host.CurrentSettings.Notifications;
            ShowWaiting();
            foreach (var s in sessions)
            {
                var state = s.GetState();
                if (notifications.LowBattery && !s.IsSimulated && _watch.BatteryLow(s.Id, state))
                    Notify(HostText.T("Notify.BatteryTitle"), HostText.F("Notify.BatteryText", state.BatteryPercent), ToolTipIcon.Warning);
            }
            if (++_stateTicks % 30 != 0 || !notifications.OtherPrograms || _host.HasClient) return;
            if (Interlocked.Exchange(ref _scanning, 1) != 0) return;
            // A snapshot of the process list, off the tray thread.
            Task.Run(() =>
            {
                try
                {
                    var names = SenseBridge.Diagnostics.ConflictCheck.Scan().Conflicts.Select(c => c.Name).ToList();
                    _ui.Post(_ =>
                    {
                        foreach (var name in _watch.NewPrograms(names))
                            Notify(HostText.F("Notify.ProgramTitle", name), HostText.T("Notify.ProgramText"), ToolTipIcon.Warning);
                    }, null);
                }
                finally
                {
                    Volatile.Write(ref _scanning, 0);
                }
            });
        }

        /// <summary>The taskbar may have turned light or dark.</summary>
        private void OnPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e) => _ui.Post(_ => UpdateState(), null);

        private void UpdateState()
        {
            var sessions = _host.Sessions;
            _stateTimer.Enabled = sessions.Count > 0;
            CheckNotifications(sessions);
            string state;
            var tip = "SenseBridge";
            if (sessions.Count == 0)
            {
                state = "none";
                tip += HostText.T("Tray.NoController");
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
            if (_demo is not null) tip += HostText.T("Tray.Demo");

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
                _icon.ShowBalloonTip(4000, "SenseBridge", HostText.T("Tray.AppMissing"), ToolTipIcon.Warning);
                return;
            }
            Process.Start(new ProcessStartInfo(app) { UseShellExecute = false, Arguments = _demo is null ? "" : "--demo" });
        }

        private void PanicRestore()
        {
            var (reverted, failed) = _host.PanicRestore();
            _icon.ShowBalloonTip(4000, "SenseBridge",
                failed == 0 ? HostText.F("Tray.Restored", reverted) : HostText.F("Tray.RestoreFailed", failed),
                failed == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }

        /// <summary>
        /// The controller and its battery, what games see (saved in the running profile), the profile, the microphone.
        /// </summary>
        private void FillMenu()
        {
            var sessions = _host.Sessions;
            var first = sessions.Count > 0 ? sessions[0] : null;
            if (first is null)
            {
                _controller.Text = HostText.T("Tray.Menu.NoController");
            }
            else
            {
                var state = first.GetState();
                var transport = first.Transport == Protocol.Transport.Usb ? "USB" : "Bluetooth";
                var charging = state.Charging == Protocol.ChargingState.Charging ? HostText.T("Tray.Menu.Charging") : "";
                _controller.Text = $"{first.Kind} · {transport} · {state.BatteryPercent} %{charging}";
            }

            var real = sessions.FirstOrDefault(s => !s.IsSimulated);
            var mode = real is null ? EmulationMode.Off : _host.EmulationOf(real);
            _gamesSee.Text = HostText.F("Tray.Menu.GamesSee", ModeName(mode));
            _gamesSee.DropDownItems.Clear();
            foreach (var m in (EmulationMode[])[EmulationMode.Off, EmulationMode.Xbox360, EmulationMode.DualShock4, EmulationMode.DualSense])
            {
                var choice = m;
                _gamesSee.DropDownItems.Add(new ToolStripMenuItem(ModeName(m), null, (_, _) => _host.SetEmulation(choice)) { Checked = m == mode });
            }
            // Nothing to stand in for without a real controller (a demo replays a recording).
            _gamesSee.Enabled = real is not null;

            var (_, active, _) = _host.CurrentProfile;
            var names = _host.ProfileNames;
            string NameOf(string id, string name) =>
                !string.IsNullOrWhiteSpace(name) ? name.Trim() : id == SenseBridge.Profiles.Profile.DefaultId ? HostText.T("Tray.Menu.DefaultProfile") : id;
            var activeName = names.FirstOrDefault(p => p.Id == active) is { Id: not null } a ? NameOf(a.Id, a.Name) : NameOf(active, "");
            _profile.Text = HostText.F("Tray.Menu.Profile", activeName);
            _profile.DropDownItems.Clear();
            foreach (var (id, name) in names)
            {
                var choice = id;
                _profile.DropDownItems.Add(new ToolStripMenuItem(NameOf(id, name), null, (_, _) => _host.ChooseProfile(choice)) { Checked = id == active });
            }

            _mic.Visible = _host.MicControlOn;
            _mic.Text = _host.MicMuted ? HostText.T("Tray.Menu.MicOn") : HostText.T("Tray.Menu.MicOff");

            // The submenus' windows are made here, on the tray's thread. Assistive software opens a submenu through UI
            // Automation from another thread; a window made there has no message loop, and the tray would wait for it for
            // ever, together with Exit and the undo at shutdown.
            _ = _gamesSee.DropDown.Handle;
            _ = _profile.DropDown.Handle;
        }

        /// <summary>
        /// Draws the menu and its two submenus into PNG files in English and Ukrainian, without showing them, once the
        /// demo controller is there; then the host exits.
        /// </summary>
        public void CaptureMenu(string dir)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 3000 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                try
                {
                    foreach (var language in (string[])["en", "uk"])
                    {
                        HostText.SetLanguage(language);
                        ApplyLanguage();
                        FillMenu();
                        var folder = Directory.CreateDirectory(Path.Combine(dir, language)).FullName;
                        Draw(_icon.ContextMenuStrip!, Path.Combine(folder, "tray-menu.png"));
                        Draw(_gamesSee.DropDown, Path.Combine(folder, "tray-games-see.png"));
                        Draw(_profile.DropDown, Path.Combine(folder, "tray-profile.png"));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "The tray menu could not be captured");
                }
                ExitThread();
            };
            timer.Start();
        }

        private static void Draw(ToolStripDropDown menu, string path)
        {
            menu.PerformLayout();
            menu.Size = menu.GetPreferredSize(Size.Empty);
            using var bitmap = new Bitmap(menu.Width, menu.Height);
            menu.DrawToBitmap(bitmap, new Rectangle(Point.Empty, menu.Size));
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }

        private static string ModeName(EmulationMode mode) => mode switch
        {
            EmulationMode.Xbox360 => HostText.T("Tray.Menu.Mode.Xbox360"),
            EmulationMode.DualShock4 => HostText.T("Tray.Menu.Mode.DualShock4"),
            EmulationMode.DualSense => HostText.T("Tray.Menu.Mode.DualSense"),
            _ => HostText.T("Tray.Menu.Mode.Off"),
        };

        /// <summary>Menu text in the current interface language (also after the window changed it).</summary>
        private void ApplyLanguage()
        {
            _open.Text = HostText.T("Tray.Open");
            _panic.Text = HostText.T("Tray.Panic");
            _exit.Text = HostText.T("Tray.Exit");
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
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
                _stateTimer.Dispose();
                _icon.Dispose();
                foreach (var icon in _icons.Values) icon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
