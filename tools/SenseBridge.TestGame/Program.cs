using System.Diagnostics;
using System.Globalization;
using SenseBridge.Audio;
using SenseBridge.Hid;
using SenseBridge.Protocol;
using SenseBridge.Triggers;

// SenseBridge TestGame (SPEC §4.3): behaves like a game with native DualSense support, so a virtual DualSense can be
// checked without commercial games. It finds a DualSense (the virtual one by default), sends output report 0x02 with
// trigger effects and lights on a script, and plays 4 channels at 48 kHz into the DualSense's own sound device: a tone
// in channels 1–2 (speaker), a sweep and clicks in 3–4 (haptics). Every action is logged with a timestamp that other
// processes on this PC can compare against (Stopwatch ticks are system-wide).
//
//   testgame [--real] [--seconds N] [--no-audio] [--no-output]

Console.OutputEncoding = System.Text.Encoding.UTF8;
var real = args.Contains("--real");
var seconds = Option("--seconds") is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : 10;
var started = Stopwatch.GetTimestamp();

// ── The controller ───────────────────────────────────────────────────────────
var pads = HidApi.Enumerate(0x054C, 0x0CE6);
var pad = pads.FirstOrDefault(p => (p.SerialNumber?.StartsWith("SBV", StringComparison.Ordinal) ?? false) != real);
Log(pad is null
    ? $"No {(real ? "real" : "virtual")} DualSense found ({pads.Count} DualSense HID devices)."
    : $"DualSense: {(real ? "real" : "virtual")} {pad.BusType}, serial {pad.SerialNumber ?? "none"}");

// ── Its sound device ─────────────────────────────────────────────────────────
AudioEndpoint? speaker = null;
if (!args.Contains("--no-audio"))
{
    var all = AudioEndpoints.List(AudioFlow.Render);
    // The virtual one's USB serial starts with SBV; a real DualSense has none.
    speaker = all.FirstOrDefault(e => e.UsbInstanceId is { } usb && usb.Contains("VID_054C&PID_0CE6", StringComparison.OrdinalIgnoreCase) &&
                                       usb.Contains(@"\SBV", StringComparison.Ordinal) != real);
    Log(speaker is null ? "No DualSense sound device found." : $"Sound device: {speaker.Name}");
}

using var device = pad is not null && !args.Contains("--no-output") ? HidApi.Open(pad) : null;
using var stream = speaker is not null ? AudioRenderer.Open(speaker.Id) : null;

// ── Sound: tone in 1–2, sweep and clicks in 3–4 ──────────────────────────────
long frame = 0;
var clickEvery = 0;
if (stream is not null)
{
    var rate = stream.SampleRate;
    clickEvery = rate / 2;
    Log($"Playing {stream.Channels} channels at {rate} Hz (the sound device mixes in 32-bit float).");
    stream.Fill = (block, frames) =>
    {
        var ch = stream.Channels;
        var queued = stream.QueuedFrames;
        for (var i = 0; i < frames; i++, frame++)
        {
            var t = frame / (double)rate;
            var tone = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * t));
            var sweepHz = 50 + 250 * (t % 2) / 2;
            var sweep = (float)(0.4 * Math.Sin(2 * Math.PI * sweepHz * t));
            var click = frame % clickEvery < rate / 1000 ? 1f : 0f; // 1 ms at full scale every 500 ms
            if (frame % clickEvery == 0)
            {
                // When this frame reaches the device: now plus what is already queued ahead of it.
                var due = Stopwatch.GetTimestamp() + (long)((queued + i) / (double)rate * Stopwatch.Frequency);
                Log(string.Create(CultureInfo.InvariantCulture, $"click #{frame / clickEvery} written, due at {Ms(due):0.0} ms (system time)"));
            }
            var o = i * ch;
            if (ch > 0) block[o] = tone;
            if (ch > 1) block[o + 1] = tone;
            if (ch > 2) block[o + 2] = click > 0 ? click : sweep;
            if (ch > 3) block[o + 3] = sweep;
        }
    };
    stream.Start();
}

// ── Output 0x02 on a script ──────────────────────────────────────────────────
var steps = new (double At, string What, Action<byte[]> Edit)[]
{
    (0, "lightbar red, R2 weapon 2-6 strength 8", r =>
    {
        Lightbar(r, 255, 0, 0);
        Trigger(r, right: true, (ref TriggerEffect e) => TriggerEffects.Weapon(ref e, 2, 6, 8));
    }),
    (2, "lightbar green, L2 vibration at 3, amplitude 6, 40 Hz", r =>
    {
        Lightbar(r, 0, 255, 0);
        Trigger(r, right: false, (ref TriggerEffect e) => TriggerEffects.Vibration(ref e, 3, 6, 40));
    }),
    (4, "lightbar blue, rumble 128/64", r =>
    {
        Lightbar(r, 0, 0, 255);
        Rumble(r, 128, 64);
    }),
    (6, "lightbar white, triggers off, rumble off", r =>
    {
        Lightbar(r, 255, 255, 255);
        Rumble(r, 0, 0);
        Trigger(r, right: true, (ref TriggerEffect e) => TriggerEffects.Off(ref e));
        Trigger(r, right: false, (ref TriggerEffect e) => TriggerEffects.Off(ref e));
    }),
};
var next = 0;
while (Stopwatch.GetElapsedTime(started).TotalSeconds < seconds)
{
    var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
    if (device is not null && next < steps.Length && elapsed >= steps[next].At)
    {
        var report = new byte[48];
        report[0] = 0x02;
        steps[next].Edit(report);
        device.Write(report);
        Log($"output 0x02: {steps[next].What}");
        next++;
    }
    Thread.Sleep(10);
}

// ── Input: what a game reads from the pad ────────────────────────────────────
if (device is not null)
{
    var buffer = new byte[64];
    var reports = 0;
    var first = Stopwatch.GetTimestamp();
    var last = Array.Empty<byte>();
    while (Stopwatch.GetElapsedTime(first).TotalSeconds < 2)
    {
        var n = device.Read(buffer, 100);
        if (n <= 0) continue;
        reports++;
        last = buffer[..n];
    }
    Log(last.Length == 0
        ? "Input: no reports in 2 s."
        : string.Create(CultureInfo.InvariantCulture,
            $"Input: {reports / 2.0:0} reports/s, report 0x{last[0]:X2} of {last.Length} bytes, sticks {last[1]} {last[2]} {last[3]} {last[4]}, triggers {last[5]} {last[6]}, counter {last[7]}, battery byte 0x{last[53]:X2}"));
}
Log("Done.");
return 0;

static void Lightbar(byte[] r, byte red, byte green, byte blue)
{
    r[2] |= 0x04; // flag 1: lightbar
    (r[45], r[46], r[47]) = (red, green, blue);
}

static void Rumble(byte[] r, byte left, byte right)
{
    r[1] |= 0x01; // flag 0: compatible vibration
    r[3] = right;
    r[4] = left;
}

static void Trigger(byte[] r, bool right, EffectEdit edit)
{
    var e = TriggerEffect.Off;
    edit(ref e);
    r[1] |= right ? (byte)0x04 : (byte)0x08;
    ((ReadOnlySpan<byte>)e).CopyTo(r.AsSpan(right ? 11 : 22, TriggerEffect.Size));
}

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

void Log(string text) =>
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[{Stopwatch.GetElapsedTime(started).TotalMilliseconds,8:0.0} ms | {Ms(Stopwatch.GetTimestamp()),12:0.0}] {text}"));

static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

delegate void EffectEdit(ref TriggerEffect effect);
