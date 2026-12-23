using System.Diagnostics;
using System.Globalization;
using SenseBridge;
using SenseBridge.Devices;
using SenseBridge.Diagnostics;
using SenseBridge.Haptics;
using SenseBridge.Hid;
using SenseBridge.Logging;
using SenseBridge.Protocol;
using SenseBridge.Recovery;
using SenseBridge.Threading;
using SenseBridge.Triggers;
using SenseBridge.Virtual;
using SenseBridge.Virtual.UsbIp;
using Serilog;

Console.OutputEncoding = System.Text.Encoding.UTF8;
AppLog.Initialize("cli");
CrashGuard.InstallGlobalHandlers();
try
{
    var command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
    return command switch
    {
        "status" => Status(watch: args.Contains("--watch"), Option(args, "--simulate")),
        "perf" => Perf(args),
        "soak" => Soak(args),
        "demo-generate" => DemoGenerate(args),
        "panic-restore" => PanicRestore(),
        "bt-check" => BtCheck(),
        "diag" => Diag(args),
        "--version" or "version" => Version(),
        "led" => WithController(args, (ref OutputState o, string[] a) =>
        {
            o.LightbarR = byte.Parse(a[0], CultureInfo.InvariantCulture);
            o.LightbarG = byte.Parse(a[1], CultureInfo.InvariantCulture);
            o.LightbarB = byte.Parse(a[2], CultureInfo.InvariantCulture);
        }, 3),
        "rumble" => WithController(args, (ref OutputState o, string[] a) =>
        {
            o.RumbleLeft = byte.Parse(a[0], CultureInfo.InvariantCulture);
            o.RumbleRight = byte.Parse(a[1], CultureInfo.InvariantCulture);
        }, 2),
        "trigger" => WithController(args, ApplyTrigger, 2),
        "emulate" => Emulate(args),
        "audio" => OperatingSystem.IsWindows() && Option(args, "--pid") is { } pid ? ProgramLevel(int.Parse(pid, CultureInfo.InvariantCulture), args) : AudioList(),
        "haptics" => OperatingSystem.IsWindows() ? Haptics(args) : 3,
        "xinput" => XInputWatch(),
        "emulation-check" => EmulationCheck(),
        _ => Help(),
    };
}
catch (Exception ex)
{
    Log.Error(ex, "CLI failed");
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

static string? Option(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static DeviceManager CreateManager(string? simulate) =>
    simulate is null ? new DeviceManager() : new DeviceManager([new SimulatedDeviceSource(simulate)]);

static int WithController(string[] args, OutputEdit edit, int argCount)
{
    var a = args.Skip(1).ToArray();
    if (a.Length < argCount) return Help();
    using var manager = new DeviceManager();
    manager.Scan();
    var session = manager.Sessions.Count > 0 ? manager.Sessions[0] : null;
    if (session is null)
    {
        Console.Error.WriteLine("No controller could be opened. Run 'sensebridge status'.");
        return 2;
    }

    var output = session.GetOutput();
    edit(ref output, a);
    session.SetOutput(output);
    var trailing = a.Length - argCount;
    var seconds = args[0] == "trigger" ? 5.0 : 3.0;
    if (trailing > 0 && double.TryParse(a[^1], CultureInfo.InvariantCulture, out var sec) &&
        args[0] != "trigger") seconds = sec;
    Console.WriteLine($"{session.Kind} {session.Transport}: applied, holding {seconds:F1} s");
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    var rate = session.OutputRate.Snapshot();
    Console.WriteLine($"Output reports sent: {rate.Total}");
    return 0;
}

static void ApplyTrigger(ref OutputState o, string[] a)
{
    var effect = TriggerEffect.Off;
    int P(int i) => int.Parse(a[i], CultureInfo.InvariantCulture);
    var mode = a[1].ToLowerInvariant();
    var ok = mode switch
    {
        "off" => true,
        "feedback" => TriggerEffects.Feedback(ref effect, P(2), P(3)),
        "weapon" => TriggerEffects.Weapon(ref effect, P(2), P(3), P(4)),
        "vibration" => TriggerEffects.Vibration(ref effect, P(2), P(3), P(4)),
        "bow" => TriggerEffects.Bow(ref effect, P(2), P(3), P(4), P(5)),
        "galloping" => TriggerEffects.Galloping(ref effect, P(2), P(3), P(4), P(5), P(6)),
        "machine" => TriggerEffects.Machine(ref effect, P(2), P(3), P(4), P(5), P(6), P(7)),
        _ => throw new ArgumentException($"Unknown trigger mode '{a[1]}'"),
    };
    if (!ok) throw new ArgumentException("Trigger parameters out of range (see docs/PROTOCOL.md §5)");

    switch (a[0].ToUpperInvariant())
    {
        case "L2": o.LeftTrigger = effect; break;
        case "R2": o.RightTrigger = effect; break;
        default: throw new ArgumentException("Trigger must be L2 or R2");
    }
}

// Shows the first controller to games as a virtual Xbox 360 pad, DualShock 4 or DualSense until Enter, Ctrl+C or
// --seconds (SPEC §10.2, §10.3). For checking emulation without the window; close SenseBridge first, or both would
// read the controller. The virtual DualSense prints what happens to its sound each second (the Phase 5 measurements)
// and can record it with --wav.
static int Emulate(string[] args)
{
    var mode = args.Length < 2 ? EmulationMode.Off : args[1].ToLowerInvariant() switch
    {
        "x360" => EmulationMode.Xbox360,
        "ds4" => EmulationMode.DualShock4,
        "ds" or "dualsense" => EmulationMode.DualSense,
        _ => EmulationMode.Off,
    };
    var seconds = Option(args, "--seconds") is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : 0;
    var wavPath = Option(args, "--wav");
    if (mode == EmulationMode.Off) return Help();
    if (!OperatingSystem.IsWindows()) return 3;
    var journal = Journal();
    var leftover = journal.RevertAll("emulate: changes left from another run").Reverted;
    if (leftover > 0) Console.WriteLine($"Undid {leftover} change(s) left from an earlier run.");

    using var manager = new DeviceManager();
    manager.Scan();
    var controller = manager.Sessions.Count > 0 ? manager.Sessions[0] : null;
    if (controller is null)
    {
        Console.Error.WriteLine("No controller could be opened. Run 'sensebridge status'.");
        return 2;
    }

    var hide = !args.Contains("--no-hide");
    var hidHide = new HidHideService(new HidHideDriver(), journal);
    // A virtual DualSense brings a sound device: Windows must not make it the PC's default.
    var audioGuard = mode == EmulationMode.DualSense ? SenseBridge.Audio.AudioDefaultsGuard.Snapshot() : null;
    var feedback = new DirectFeedback(controller);
    EmulationSession emulation;
    try
    {
        emulation = EmulationSession.Start(controller, mode, hide ? hidHide : null, Environment.ProcessPath!, 1, feedback);
    }
    catch (HidHideBusyException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 6;
    }
    using var session = emulation;
    Console.WriteLine($"{controller.Kind} ({controller.Transport}) is now a virtual {session.Name}.");
    Console.WriteLine(session.Hidden ? "The real controller is hidden from games." :
        hide ? "HidHide is not installed: games also see the real controller." : "The real controller stays visible (--no-hide).");
    Console.WriteLine("Check with 'sensebridge xinput' or joy.cpl. Press Enter to stop.");
    using var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Set();
    };
    session.Detached += stop.Set;
    _ = Task.Run(() =>
    {
        Console.ReadLine();
        stop.Set();
    });
    using var wav = wavPath is not null && session.DualSenseDevice is { } dsDevice ? new WavWriter(wavPath, DualSenseDevice.RenderChannels, DualSenseDevice.SampleRate) : null;
    if (wav is not null) session.DualSenseDevice!.RenderTap = wav.Append;
    // --haptics: the game's actuator channels go on to the real controller's (instead of a WAV file).
    using var haptics = args.Contains("--haptics") && session.DualSenseDevice is { } game &&
                        SenseBridge.Audio.AudioEndpoints.OfController(controller.Path, SenseBridge.Audio.AudioFlow.Render) is { } endpoint
        ? HapticsPlayer.Open(endpoint.Id)
        : null;
    if (haptics is not null)
    {
        haptics.Follow(session.DualSenseDevice!);
        haptics.SoundStarted += () => feedback.SetAudioHaptics(true);
        Console.WriteLine("The game's haptics play on the controller.");
    }
    var started = Stopwatch.GetTimestamp();
    var ticks = 0;
    while (!stop.Wait(1000))
    {
        if (audioGuard is not null && ++ticks <= 8 && audioGuard.Restore() > 0)
            Console.WriteLine("Windows made the virtual DualSense the default sound device; the previous one is back.");
        if (haptics is not null)
        {
            var h = haptics.TakeStats();
            if (!h.Sounding) feedback.SetAudioHaptics(false);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"haptics: L {h.PeakLeft:0.00} R {h.PeakRight:0.00}, {(h.Sounding ? "sounding" : "quiet")}, underruns {h.Underruns}, dropped {h.Dropped}"));
        }
        if (session.Audio is { } audio)
        {
            PrintAudio(audio.Take(), session.IsoStats);
            foreach (var click in audio.TakeClicks())
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"click received at {click:0.0} ms (system time)"));
        }
        if (seconds > 0 && Stopwatch.GetElapsedTime(started).TotalSeconds >= seconds) break;
    }
    if (session.Audio is { } final)
    {
        var t = final.Take();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Sound in total: {t.Packets} packets ({t.Packets / Math.Max(1, Stopwatch.GetElapsedTime(started).TotalSeconds):0} per s over the run), {t.Bytes / 1024} KiB, {t.Urbs} URBs; microphone {t.CapturePackets} packets of silence."));
    }
    if (wav is not null) Console.WriteLine($"Sound recorded to {wavPath}.");
    // SPEC §7.1: input report → virtual controller ≤ 1 ms p99, nothing allocated on the read thread.
    var latency = controller.ProcessingLatency.Snapshot();
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"Input report → virtual controller: p50 {latency.P50Ms * 1000:0.0} µs, p99 {latency.P99Ms * 1000:0.0} µs, max {latency.MaxMs * 1000:0.0} µs over {latency.Count} reports; read thread allocated {controller.ReaderAllocatedBytes} bytes."));
    Console.WriteLine("Stopping: the virtual controller goes away and the real one is shown again.");
    return 0;
}

// What one program plays, as levels each second (checks Windows' process loopback without touching a controller).
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static int ProgramLevel(int processId, string[] args)
{
    var seconds = Option(args, "--seconds") is { } s ? int.Parse(s, CultureInfo.InvariantCulture) : 5;
    using var capture = SenseBridge.Audio.AudioCapture.OpenProcess(processId);
    capture.Start();
    Console.WriteLine($"What process {processId} plays ({capture.Channels} channels, {capture.SampleRate} Hz):");
    for (var i = 0; i < seconds; i++)
    {
        Thread.Sleep(1000);
        var (peak, packets) = capture.TakeLevel();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  peak {peak:0.0000}  packets {packets}"));
    }
    return 0;
}

// Sound devices and the USB device each belongs to (finds the controller's own sound device).
static int AudioList()
{
    if (!OperatingSystem.IsWindows()) return 3;
    foreach (var flow in (SenseBridge.Audio.AudioFlow[])[SenseBridge.Audio.AudioFlow.Render, SenseBridge.Audio.AudioFlow.Capture])
    {
        var defaultId = SenseBridge.Audio.AudioEndpoints.DefaultId(flow, SenseBridge.Audio.AudioRole.Multimedia);
        Console.WriteLine(flow == SenseBridge.Audio.AudioFlow.Render ? "Output devices:" : "Input devices:");
        var mics = new SenseBridge.Audio.WindowsMicrophones();
        foreach (var e in SenseBridge.Audio.AudioEndpoints.List(flow))
        {
            var muted = flow == SenseBridge.Audio.AudioFlow.Capture && mics.IsMuted(e.Id) == true ? "  (muted)" : "";
            Console.WriteLine($"  {(e.Id == defaultId ? "*" : " ")} {e.Name}  {PrivacyMasker.Default.Mask(e.UsbInstanceId ?? "(not USB)")}{muted}");
        }
    }
    return 0;
}

// Haptics from sound on a wired DualSense (SPEC §10.4) until Enter, Ctrl+C or --seconds: what the PC plays (system),
// a test sweep (test), or synthesized classic rumble (rumble). Prints levels, latency and CPU each second. Close
// SenseBridge first, or both would drive the controller.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static int Haptics(string[] args)
{
    var source = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1].ToLowerInvariant() : "system";
    if (source is not ("system" or "test" or "rumble" or "measure" or "app")) return Help();
    // --motors keeps the motor fields marked, as without haptics: the controller should then ignore the sound.
    var motors = args.Contains("--motors");
    var seconds = Option(args, "--seconds") is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : 0;
    var gain = Option(args, "--gain") is { } g ? double.Parse(g, CultureInfo.InvariantCulture) : 1;
    using var manager = new DeviceManager();
    manager.Scan();
    var controller = manager.Sessions.FirstOrDefault(c => c.Kind is ControllerKind.DualSense or ControllerKind.DualSenseEdge);
    if (controller is null)
    {
        Console.Error.WriteLine("No DualSense could be opened. Run 'sensebridge status'.");
        return 2;
    }
    var endpoint = SenseBridge.Audio.AudioEndpoints.OfController(controller.Path, SenseBridge.Audio.AudioFlow.Render);
    if (endpoint is null)
    {
        Console.Error.WriteLine("The controller's sound device was not found: haptics from sound need a USB cable.");
        return 2;
    }
    using var player = HapticsPlayer.Open(endpoint.Id);
    player.Settings = new HapticsSettings { Gain = gain };
    if (Option(args, "--ceiling") is { } ceiling) player.Ceiling = float.Parse(ceiling, CultureInfo.InvariantCulture);
    var (bufferMs, engineMs) = player.DeviceLatency;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"Haptics on '{endpoint.Name}' ({player.SampleRate} Hz, buffer {bufferMs:0.0} ms, engine {engineMs:0.0} ms)."));
    var stop = new ManualResetEventSlim();

    SenseBridge.Audio.AudioCapture? capture = null;
    if (source == "system")
    {
        var id = SenseBridge.Audio.AudioEndpoints.DefaultId(SenseBridge.Audio.AudioFlow.Render, SenseBridge.Audio.AudioRole.Multimedia);
        if (id is null)
        {
            Console.Error.WriteLine("Windows has no default sound device.");
            return 2;
        }
        var self = string.Equals(id, endpoint.Id, StringComparison.OrdinalIgnoreCase);
        // --speaker: the PC's sound on the controller's speaker too.
        capture = player.Listen(id, loopback: true, skipActuators: self, haptics: true, speaker: args.Contains("--speaker") && !self);
        Console.WriteLine($"Source: what the PC plays ({capture.Channels} channels, {capture.SampleRate} Hz{(self ? ", the controller itself" : "")}). Play some music.");
    }
    else if (source == "app")
    {
        // One program's sound: --pid N, or --app name(.exe) for the first such process running.
        var name = Option(args, "--app");
        var pid = Option(args, "--pid") is { } p ? int.Parse(p, CultureInfo.InvariantCulture)
            : name is not null ? Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)).FirstOrDefault()?.Id ?? 0 : 0;
        if (pid == 0)
        {
            Console.Error.WriteLine("Name the program: --pid N or --app name.exe (it must be running).");
            return 2;
        }
        capture = player.ListenToProgram(pid);
        Console.WriteLine($"Source: what process {pid} plays (and the processes it started).");
    }
    else if (source == "test")
    {
        player.PlayTest(seconds > 0 ? seconds : 5);
        Console.WriteLine("Source: a 40-250 Hz sweep on both actuators.");
    }
    // --listen: the controller's microphone too, its loudest sample printed each second (diagnostics).
    using var listen = args.Contains("--listen") && SenseBridge.Audio.AudioEndpoints.OfController(controller.Path, SenseBridge.Audio.AudioFlow.Capture) is { } heard
        ? HapticsProbe.Listen(heard.Id)
        : null;
    HapticsProbe? probe = null;
    if (source == "measure")
    {
        var mic = SenseBridge.Audio.AudioEndpoints.OfController(controller.Path, SenseBridge.Audio.AudioFlow.Capture);
        if (mic is null)
        {
            Console.Error.WriteLine("The controller's microphone was not found.");
            return 2;
        }
        var pulses = Option(args, "--pulses") is { } n ? int.Parse(n, CultureInfo.InvariantCulture) : 20;
        if (Option(args, "--via") == "button")
        {
            // A button's click against its input report: what the microphone's own path adds.
            probe = HapticsProbe.ListenToButtons(controller, mic.Id, pulses);
            Console.WriteLine($"Press a face button {pulses} times, about a second apart, firmly enough to click.");
        }
        else if (Option(args, "--via") == "rumble")
        {
            // The same pulses as classic rumble (output reports): what the microphone's own path adds.
            motors = true;
            var rumble = controller.GetOutput();
            probe = HapticsProbe.Start(() =>
            {
                rumble.RumbleLeft = rumble.RumbleRight = 255;
                controller.SetOutput(rumble);
                Thread.Sleep(40);
                rumble.RumbleLeft = rumble.RumbleRight = 0;
                controller.SetOutput(rumble);
            }, mic.Id, pulses);
        }
        else probe = HapticsProbe.Start(HapticsProbe.HapticsPulse(player), mic.Id, pulses);
        Console.WriteLine($"Pulses on both actuators, heard by '{mic.Name}'. Keep the controller still and the room quiet.");
    }
    Console.WriteLine("Press Enter to stop.");

    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Set();
    };
    _ = Task.Run(() =>
    {
        Console.ReadLine();
        stop.Set();
    });
    var gone = false;
    manager.Disconnected += (s, reason) =>
    {
        if (s != controller) return;
        gone = true;
        Console.WriteLine($"The controller disconnected ({reason}).");
        stop.Set();
    };
    // While sound drives the actuators the motor fields stay unmarked, or the controller ignores the sound (PROTOCOL.md §11).
    var output = controller.GetOutput();
    var metrics = new ProcessMetrics();
    metrics.Sample();
    var started = Stopwatch.GetTimestamp();
    var lastPrint = started;
    var first = true;
    var rumbleStep = -1;
    while (!stop.Wait(20))
    {
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var on = !motors && (source is "rumble" or "measure" || player.Sounding);
        if (on != output.AudioHaptics || first)
        {
            output.AudioHaptics = on;
            if (args.Contains("--speaker")) (output.Sound, output.SpeakerVolume) = (SoundRoute.Speaker, 100);
            controller.SetOutput(output);
            first = false;
        }
        if (source == "rumble" && (int)elapsed != rumbleStep)
        {
            // Heavy, light, both, off: one second each.
            rumbleStep = (int)elapsed;
            var (heavy, light) = ((int)elapsed % 4) switch { 0 => (255, 0), 1 => (0, 255), 2 => (160, 160), _ => (0, 0) };
            player.SetRumble((byte)heavy, (byte)light);
            Console.WriteLine($"Rumble: heavy {heavy}, light {light}");
        }
        if (Stopwatch.GetElapsedTime(lastPrint).TotalSeconds >= 1)
        {
            lastPrint = Stopwatch.GetTimestamp();
            var t = player.TakeStats();
            var p = metrics.Sample();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"L {t.PeakLeft:0.00} R {t.PeakRight:0.00}  latency {t.LatencyMs:0.0} ms (source {player.SourceDelayMs:0.0}, device {player.PendingMs:0.0})  underruns {t.Underruns}  dropped {t.Dropped}  {(t.Sounding ? "sound" : "quiet")}  CPU {p.CpuPercent:0.0} %{(listen is null ? "" : $"  mic {listen.TakeLoudest():0.000}")}"));
        }
        if (seconds > 0 && elapsed >= seconds || probe is { Done: true }) break;
    }
    capture?.Dispose();
    if (probe is not null)
    {
        probe.Dispose();
        var r = probe.Results.Order().ToArray();
        Console.WriteLine(r.Length == 0
            ? $"The microphone heard none of the pulses (loudest sample {probe.Loudest:0.000}). Is it muted?"
            : string.Create(CultureInfo.InvariantCulture,
                $"Pulse → actuators heard: {r.Length} pulses, min {r[0]:0.0} ms, median {r[r.Length / 2]:0.0} ms, max {r[^1]:0.0} ms; missed {probe.Missed}; loudest {probe.Loudest:0.00}."));
    }
    if (gone) return 2;
    output.AudioHaptics = false;
    controller.SetOutput(output);
    return 0;
}

// What Windows reports through XInput for slots 1–4, as it changes, until Ctrl+C.
// What a game sees (not on HidHide's allow list): one line of JSON for the window's Check button.
static int EmulationCheck()
{
    Console.WriteLine(EmulationProbe.Run().ToJson());
    return 0;
}

static int XInputWatch()
{
    Console.WriteLine("XInput slots 1-4. Press Ctrl+C to stop.");
    using var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Set();
    };
    var last = new string?[4];
    while (!stop.Wait(50))
    {
        for (var i = 0; i < 4; i++)
        {
            var line = XInput.Describe(i);
            if (line == last[i]) continue;
            last[i] = line;
            Console.WriteLine($"{i + 1}: {line}");
        }
    }
    return 0;
}

static int Help()
{
    Console.WriteLine("""
        sensebridge — DualSense / DualShock 4 tool

        Commands:
          status [--watch] [--simulate FILE]   List controllers (battery, transport, firmware, report rate)
          perf [--seconds N] [--simulate FILE] Measure input rate, processing latency, allocations, GC,
                                               CPU/RAM and the jitter of a 10.67 ms real-time ticker
          soak [--cycles N] [--simulate FILE]  Plug a simulated controller in and out N times (default 100) and
                                               check that no threads, handles or memory are left behind
          demo-generate FILE                   Write a synthetic demo session log (no controller needed)
          led R G B [sec]                      Set lightbar color (0-255), hold for sec (default 3)
          rumble LEFT RIGHT [sec]              Rumble motors 0-255
          trigger L2|R2 MODE ARGS              off | feedback POS STR | weapon START END STR |
                                               vibration POS AMP FREQ | bow START END STR SNAP |
                                               galloping START END FOOT1 FOOT2 FREQ |
                                               machine START END A B FREQ PERIOD   (holds 5 s)
          emulate x360|ds4|ds [--no-hide]      Show the controller to games as a virtual Xbox 360 pad,
                  [--seconds N] [--wav FILE]   DualShock 4 or DualSense until Enter (needs usbip-win2; hides
                  [--haptics]                  the real one with HidHide). The DualSense prints its sound
                                               each second, records it with --wav, and with --haptics plays
                                               the game's haptics on the real controller (USB)
          xinput                               Watch what Windows sees through XInput (slots 1-4)
          emulation-check                      What another program sees: XInput slots, virtual and real
                                               Sony controllers (one line of JSON)
          haptics [system|app|test|rumble|     Haptics from sound on a wired DualSense: what the PC plays,
                   measure] [--pid N|--app X]  one program's sound,
                  [--seconds N] [--gain G]     a test sweep, or classic rumble played on the actuators.
                  [--speaker] [--listen]       Prints levels, latency and CPU each second. --speaker plays
                                               the PC's sound on the controller's speaker too, --listen
                                               prints what its microphone hears; measure times pulses
                                               with the microphone (--via button: button clicks)
          diag [FILE.zip]                      Save a diagnostics zip (personal data masked, nothing is sent)
          bt-check                             Can this PC use a DualSense over Bluetooth? (radios, versions,
                                               gaming dongles that hide the controller)
          panic-restore                        Undo every system change SenseBridge made (hidden devices,
                                               virtual controllers). Safe to run any time.
          version                              Show versions

        The first connected controller is used. Rumble and triggers reset when the command ends.
        """);
    return 0;
}

static int Version()
{
    Console.WriteLine($"SenseBridge {AppInfo.Version}, hidapi {HidApi.Version}");
    return 0;
}

static int Diag(string[] args)
{
    var path = Path.GetFullPath(args.Length > 1 ? args[1] : DiagnosticsBundle.DefaultFileName());
    using var manager = new DeviceManager();
    manager.Scan();
    Thread.Sleep(1100);
    DiagnosticsBundle.Create(path, new DiagnosticsInput(manager.Sessions,
        Path.Combine(SenseBridge.Settings.SettingsStore.DefaultDirectory, "settings.json"), AppName: "cli"));
    Console.WriteLine($"Diagnostics saved: {PrivacyMasker.Default.Mask(path)}");
    return 0;
}

static int BtCheck()
{
    var report = BluetoothCheck.Run();
    Console.Write(report.ToText());
    Console.WriteLine();
    Console.WriteLine(report.Verdict switch
    {
        BluetoothVerdict.Ok => "This PC can talk to a DualSense over Bluetooth directly.",
        BluetoothVerdict.Old => "A Bluetooth radio was found, but it is older than 4.2. It may work; expect stutter with HD haptics.",
        _ => "No PC Bluetooth radio found. Bluetooth features need one (BT 5.x USB dongle or a PCIe card).",
    });
    if (report.GamingAdapters.Count > 0)
        Console.WriteLine("Gaming dongles (like 8BitDo) pair the controller themselves, so Windows never sees a DualSense through them.");
    return 0;
}

static SystemJournal Journal()
{
    // Entries a running host made stay its own; older entries without an owner belong to the host when one runs.
    var journal = new SystemJournal(options: new JournalOptions { LegacyOwnerAlive = AppPaths.IsHostRunning });
    journal.RegisterHandler(new HidHideService(new HidHideDriver(), journal));
    if (OperatingSystem.IsWindows())
        journal.RegisterHandler(new SenseBridge.Audio.MicrophoneMute(new SenseBridge.Audio.WindowsMicrophones(), journal));
    return journal;
}

static int PanicRestore()
{
    if (AppPaths.IsHostRunning())
    {
        // The running host undoes its own changes too, and keeps them from coming back.
        switch (SenseBridge.Ipc.HostRequests.PanicRestore(TimeSpan.FromSeconds(2), out var done, out var left))
        {
            case SenseBridge.Ipc.HostRequests.Outcome.Done:
                Console.WriteLine(left == 0
                    ? $"SenseBridge undid {done} change(s)."
                    : $"SenseBridge undid {done} change(s); {left} could not be undone yet (details in the log).");
                return left == 0 ? 0 : 4;
            case SenseBridge.Ipc.HostRequests.Outcome.Busy:
                Console.Error.WriteLine("SenseBridge is running with its window open: use Panic restore there or in the tray menu.");
                return 5;
            default:
                Console.Error.WriteLine("SenseBridge is running but did not answer; undoing what no running program owns.");
                break;
        }
    }
    var journal = Journal();
    var pending = journal.Entries.Count;
    if (pending == 0)
    {
        Console.WriteLine("Nothing to restore: SenseBridge has no system changes recorded.");
        return 0;
    }
    var (reverted, failed) = journal.RevertAll("panic-restore (CLI)");
    Console.WriteLine($"Reverted {reverted} of {pending} change(s).");
    if (failed > 0)
        Console.WriteLine($"{failed} change(s) could not be undone; details are in the log ({PrivacyMasker.Default.Mask(AppLog.LogDirectory)}).");
    return failed == 0 ? 0 : 4;
}

static int DemoGenerate(string[] args)
{
    if (args.Length < 2) return Help();
    var path = Path.GetFullPath(args[1]);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using (var w = new StreamWriter(path)) DemoSession.Write(w);
    Console.WriteLine($"Demo session written: {PrivacyMasker.Default.Mask(path)}");
    return 0;
}

static int Status(bool watch, string? simulate)
{
    using var manager = CreateManager(simulate);
    manager.OpenFailed += (info, msg) =>
        Console.WriteLine($"! Cannot open {SonyIds.KindOf(info.ProductId)} ({info.BusType}): {msg}");
    manager.Start();
    Thread.Sleep(1300); // let the first scan finish and the input rate counter fill one window

    if (manager.Sessions.Count == 0)
    {
        Console.WriteLine("No DualSense / DualSense Edge / DualShock 4 found.");
        Console.WriteLine("Connect a controller by USB cable or pair it in Windows Bluetooth settings.");
        return 2;
    }

    Console.WriteLine($"Hotplug: {(manager.InstantHotplug ? "instant (Windows notifications)" : "polling only")}");
    do
    {
        foreach (var s in manager.Sessions)
        {
            var st = s.GetState();
            var rate = s.InputRate.Snapshot();
            Console.WriteLine($"{s.Kind,-14} {s.Transport,-9}{(s.IsSimulated ? " (simulated)" : "")} battery {st.BatteryPercent,3}% {st.Charging,-11} " +
                              $"in {rate.Hz,6:F0} Hz (interval {rate.MinIntervalMs:F1}-{rate.MaxIntervalMs:F1} ms, lost {rate.Lost})" +
                              (st.SimpleMode ? "  [BT simple mode]" : ""));
            Console.WriteLine($"    MAC {PrivacyMasker.Default.Mask(s.Info.MacAddress ?? "?")}  firmware {s.Info.FirmwareVersion ?? "?"}  " +
                              $"hardware {s.Info.HardwareVersion ?? "?"}  calibration {(s.Info.CalibrationOk ? "ok" : "missing")}");
        }
        if (watch)
        {
            Thread.Sleep(1000);
            Console.WriteLine();
        }
    } while (watch);

    return 0;
}

static int Soak(string[] args)
{
    var cycles = int.Parse(Option(args, "--cycles") ?? "100", CultureInfo.InvariantCulture);
    SessionLog log;
    if (Option(args, "--simulate") is { } file) log = SessionLog.Load(file);
    else
    {
        using var w = new StringWriter();
        DemoSession.Write(w, seconds: 1);
        log = SessionLog.Parse(w.ToString().Split('\n'));
    }
    Console.WriteLine($"Plugging a simulated controller in and out {cycles} times…");
    var result = HotplugSoak.Run(log, cycles);
    Console.WriteLine(result);
    Console.WriteLine(result.Leaks ? "Something is left behind with each cycle." : "Nothing is left behind.");
    return result.Leaks ? 1 : 0;
}

static int Perf(string[] args)
{
    var seconds = double.Parse(Option(args, "--seconds") ?? "10", CultureInfo.InvariantCulture);
    var simulate = Option(args, "--simulate");
    var metrics = new ProcessMetrics();

    using var manager = CreateManager(simulate);
    manager.Start();
    // Haptics cadence: 32 stereo frames at 3 kHz ≈ 10.67 ms (PROTOCOL.md §8).
    using var ticker = new RealtimeTicker(64 * 1000.0 / 6000);
    ticker.Start();

    Console.WriteLine($"Measuring for {seconds:0} s{(simulate is null ? "" : " (simulated controller)")}…");
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    var sample = metrics.Sample();

    Console.WriteLine();
    Console.WriteLine($"Process      {ProcessMetrics.Format(sample)}");
    var lateness = ticker.Lateness.Snapshot();
    Console.WriteLine($"RT ticker    10.67 ms period, {ticker.Ticks} ticks, MMCSS {(ticker.UsesMmcss ? "on" : "off")}, " +
                      $"high-res timer {(ticker.UsesHighResolutionTimer ? "on" : "off")}");
    Console.WriteLine($"             lateness p50 {lateness.P50Ms:0.000} ms, p99 {lateness.P99Ms:0.000} ms, max {lateness.MaxMs:0.000} ms");

    if (manager.Sessions.Count == 0) Console.WriteLine("Controller   none connected (use --simulate FILE to measure without one)");
    foreach (var s in manager.Sessions)
    {
        var rate = s.InputRate.Snapshot();
        var lat = s.ProcessingLatency.Snapshot();
        Console.WriteLine($"Controller   {s.Kind} {s.Transport}{(s.IsSimulated ? " (simulated)" : "")}: {rate.Hz:0} Hz, " +
                          $"interval {rate.MinIntervalMs:0.0}-{rate.MaxIntervalMs:0.0} ms, lost {rate.Lost}");
        Console.WriteLine($"             report → state p50 {lat.P50Ms * 1000:0.0} µs, p99 {lat.P99Ms * 1000:0.0} µs, " +
                          $"max {lat.MaxMs * 1000:0.0} µs over {lat.Count} reports");
        Console.WriteLine($"             reader thread allocations after warm-up: {s.ReaderAllocatedBytes} bytes");
    }
    return 0;
}

// One line per second about the virtual DualSense's sound: is it open, how many 1 ms packets came (1000 is real
// time), the longest pause between arrivals, the loudest sample per channel, and the USB/IP clock.
static void PrintAudio(VirtualAudioStats.Snapshot a, (long Completed, long MadeUp, long Restarts) iso) =>
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"sound {(a.IntervalPackets > 0 ? "on " : "off")} {a.IntervalPackets,5} packets/s  max gap {a.MaxGapMs,6:0.0} ms  peaks {a.Peak1,5} {a.Peak2,5} {a.Peak3,5} {a.Peak4,5}  ISO done {iso.Completed} made up {iso.MadeUp} restarts {iso.Restarts}"));

delegate void OutputEdit(ref OutputState output, string[] args);

/// <summary>4-channel 16-bit PCM to a WAV file; the sizes are written when it is closed.</summary>
internal sealed class WavWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly Lock _lock = new();
    private long _bytes;

    public WavWriter(string path, int channels, int rate)
    {
        _file = File.Create(path);
        var h = new byte[44];
        "RIFF"u8.CopyTo(h);
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BitConverter.TryWriteBytes(h.AsSpan(16), 16);
        BitConverter.TryWriteBytes(h.AsSpan(20), (short)1);
        BitConverter.TryWriteBytes(h.AsSpan(22), (short)channels);
        BitConverter.TryWriteBytes(h.AsSpan(24), rate);
        BitConverter.TryWriteBytes(h.AsSpan(28), rate * channels * 2);
        BitConverter.TryWriteBytes(h.AsSpan(32), (short)(channels * 2));
        BitConverter.TryWriteBytes(h.AsSpan(34), (short)16);
        "data"u8.CopyTo(h.AsSpan(36));
        _file.Write(h);
    }

    public void Append(ReadOnlySpan<byte> pcm)
    {
        lock (_lock)
        {
            _file.Write(pcm);
            _bytes += pcm.Length;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _file.Position = 4;
            _file.Write(BitConverter.GetBytes((int)(36 + _bytes)));
            _file.Position = 40;
            _file.Write(BitConverter.GetBytes((int)_bytes));
            _file.Dispose();
        }
    }
}

/// <summary>Game rumble and lightbar straight to the controller (the CLI has no output composer).</summary>
internal sealed class DirectFeedback(ControllerSession controller) : IGameFeedback
{
    private readonly Lock _lock = new();
    private OutputState _output = controller.GetOutput();

    public void Rumble(byte large, byte small) => Change(o =>
    {
        o.RumbleLeft = large;
        o.RumbleRight = small;
        return o;
    });

    public void Lightbar(byte r, byte g, byte b) => Change(o =>
    {
        (o.LightbarR, o.LightbarG, o.LightbarB) = (r, g, b);
        return o;
    });

    public void Clear() => Change(o =>
    {
        o.RumbleLeft = o.RumbleRight = 0;
        return o;
    });

    /// <summary>Sound drives the actuators: the motor fields stay unmarked meanwhile (PROTOCOL.md §11).</summary>
    public void SetAudioHaptics(bool on)
    {
        lock (_lock)
        {
            if (_output.AudioHaptics == on) return;
        }
        Change(o =>
        {
            o.AudioHaptics = on;
            return o;
        });
    }

    private long _lastPrint;

    public void DualSense(in DualSenseGameOutput g)
    {
        var copy = g;
        Change(o =>
        {
            if (copy.HasRumble) (o.RumbleLeft, o.RumbleRight) = (copy.RumbleLeft, copy.RumbleRight);
            if (copy.HasLeftTrigger) o.LeftTrigger = copy.LeftTrigger;
            if (copy.HasRightTrigger) o.RightTrigger = copy.RightTrigger;
            if (copy.HasLightbar) (o.LightbarR, o.LightbarG, o.LightbarB) = (copy.LightbarR, copy.LightbarG, copy.LightbarB);
            if (copy.HasPlayerLeds) o.PlayerLeds = copy.PlayerLeds;
            if (copy.HasMuteLed) o.MuteLed = copy.MuteLed;
            return o;
        });
        // At most a line a second, so a game writing at 250 Hz does not flood the console.
        var now = Environment.TickCount64;
        if (now - _lastPrint < 1000) return;
        _lastPrint = now;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"game output at {Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency:0.0} ms (system time): rumble {(copy.HasRumble ? $"{copy.RumbleLeft}/{copy.RumbleRight}" : "-")}  L2 {(copy.HasLeftTrigger ? $"mode 0x{copy.LeftTrigger[0]:X2}" : "-")}  R2 {(copy.HasRightTrigger ? $"mode 0x{copy.RightTrigger[0]:X2}" : "-")}  lightbar {(copy.HasLightbar ? $"#{copy.LightbarR:X2}{copy.LightbarG:X2}{copy.LightbarB:X2}" : "-")}"));
    }

    private void Change(Func<OutputState, OutputState> edit)
    {
        lock (_lock)
        {
            _output = edit(_output);
            if (controller.IsConnected) controller.SetOutput(_output);
        }
    }
}
