using SenseBridge.Lighting;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Theming;

namespace SenseBridge.Tests;

public class LightingTests
{
    private static LightingEngine Engine(LightEffect effect, params string[] colors) =>
        new(new LightingSettings { Effect = effect, Colors = [.. colors] }.ToParams());

    private static Rgb At(LightingEngine e, double seconds, ControllerState input = default)
    {
        var ch = new LightingEngine.Channel();
        return e.Lightbar(seconds, input, ref ch);
    }

    private static double Brightness(Rgb c) => Math.Max(c.R, Math.Max(c.G, c.B));

    [Fact]
    public void StaticIsExactAndScalesWithBrightness()
    {
        Assert.Equal(new Rgb(0x12, 0x80, 0xFE), At(Engine(LightEffect.Static, "#1280FE"), 3.7));
        var half = new LightingEngine(new LightingSettings { Effect = LightEffect.Static, Colors = ["#FF8000"], Brightness = 50 }.ToParams());
        Assert.Equal(new Rgb(128, 64, 0), At(half, 0));
    }

    [Fact]
    public void OffAndStaticDoNotAnimate()
    {
        Assert.False(Engine(LightEffect.Off).IsAnimated);
        Assert.False(Engine(LightEffect.Static, "#FFFFFF").IsAnimated);
        Assert.True(Engine(LightEffect.Rainbow).IsAnimated);
        Assert.Equal(new Rgb(0, 0, 0), At(Engine(LightEffect.Off), 1));
    }

    [Fact]
    public void BreatheGoesDimToFullAndTakesTheNextColourEachBreath()
    {
        var e = Engine(LightEffect.Breathe, "#FF0000", "#0000FF");
        Assert.True(Brightness(At(e, 0)) < 20);
        Assert.Equal(new Rgb(255, 0, 0), At(e, 2)); // middle of the first 4 s breath
        Assert.Equal(new Rgb(0, 0, 255), At(e, 6)); // middle of the second
    }

    [Fact]
    public void FlowPassesThroughEveryPaletteColour()
    {
        var e = Engine(LightEffect.Flow, "#FF0000", "#00FF00", "#0000FF");
        Assert.Equal(new Rgb(255, 0, 0), At(e, 0));
        Assert.Equal(new Rgb(0, 255, 0), At(e, 2.5));
        Assert.Equal(new Rgb(0, 0, 255), At(e, 5));
        Assert.Equal(new Rgb(255, 0, 0), At(e, 7.5));
    }

    [Fact]
    public void RainbowStaysVividAndMoves()
    {
        var e = Engine(LightEffect.Rainbow);
        var seen = new HashSet<Rgb>();
        for (var t = 0.0; t < 8; t += 0.1)
        {
            var c = At(e, t);
            Assert.True(Brightness(c) >= 200, $"dull rainbow colour {c} at {t}");
            seen.Add(c);
        }
        Assert.True(seen.Count > 50);
    }

    [Fact]
    public void HeartbeatPeaksOnTheBeat()
    {
        var e = Engine(LightEffect.Heartbeat, "#FF1744");
        Assert.True(Brightness(At(e, 0.08 * 0.85)) > 3 * Brightness(At(e, 0.6 * 0.85)));
    }

    [Fact]
    public void CandleAndAuroraStayAlive()
    {
        foreach (var e in new[] { Engine(LightEffect.Candle, "#FF5A00", "#FFB020"), Engine(LightEffect.Aurora, "#00FFC8", "#8A5CFF") })
        {
            double min = 255, max = 0;
            for (var t = 0.0; t < 20; t += 0.05)
            {
                var b = Brightness(At(e, t));
                min = Math.Min(min, b);
                max = Math.Max(max, b);
            }
            Assert.True(min > 40, "never goes dark");
            Assert.True(max - min > 30, "visibly moves");
        }
    }

    [Fact]
    public void BatteryColourFollowsCharge()
    {
        var e = Engine(LightEffect.Battery);
        var full = At(e, 0, new ControllerState { BatteryPercent = 100, Charging = ChargingState.Full });
        var low = At(e, 0.1, new ControllerState { BatteryPercent = 10, Charging = ChargingState.Full });
        Assert.True(full.G > full.R);
        Assert.True(low.R > low.G);

        var charging = new ControllerState { BatteryPercent = 50, Charging = ChargingState.Charging };
        Assert.NotEqual(Brightness(At(e, 0, charging)), Brightness(At(e, 1.3, charging)));
    }

    [Fact]
    public void ReactiveFlashesOnPressAndFades()
    {
        var e = Engine(LightEffect.Reactive, "#3050FF", "#FFFFFF");
        var ch = new LightingEngine.Channel();
        var idle = e.Lightbar(0, default, ref ch);
        var press = e.Lightbar(0.016, new ControllerState { Buttons = Buttons.Cross }, ref ch);
        Assert.True(Brightness(press) > Brightness(idle) * 2);
        for (var t = 0.032; t < 2; t += 0.016) e.Lightbar(t, new ControllerState { Buttons = Buttons.Cross }, ref ch);
        Assert.Equal(idle, e.Lightbar(2, new ControllerState { Buttons = Buttons.Cross }, ref ch));

        var pulled = e.Lightbar(2.1, new ControllerState { R2 = 255, Buttons = Buttons.R2 }, ref ch);
        Assert.True(Brightness(pulled) > Brightness(idle) * 2);
    }

    [Fact]
    public void PlayerLedModes()
    {
        static byte Leds(PlayerLedMode mode, double t, ControllerState input = default, int pattern = 0) =>
            new LightingEngine(new LightingSettings { PlayerLeds = mode, PlayerLedPattern = pattern }.ToParams()).PlayerLeds(t, input);

        Assert.Equal(0b10101, Leds(PlayerLedMode.Pattern, 0, pattern: 0b110101));
        Assert.Equal(0, Leds(PlayerLedMode.Off, 0));
        Assert.Equal(0b00111 | LightingEngine.PlayerLedsInstant,
            Leds(PlayerLedMode.Battery, 0, new ControllerState { BatteryPercent = 60, Charging = ChargingState.Discharging }));
        Assert.Equal(0b01111 | LightingEngine.PlayerLedsInstant,
            Leds(PlayerLedMode.Battery, 0.25, new ControllerState { BatteryPercent = 60, Charging = ChargingState.Charging }));
        for (var t = 0.0; t < 3; t += 0.05)
        {
            var leds = Leds(PlayerLedMode.Scanner, t) & 0x1F;
            Assert.True(leds != 0 && (leds & (leds - 1)) == 0, "exactly one LED");
        }
    }

    [Fact]
    public void ApplyKeepsRumbleAndTriggers()
    {
        var e = Engine(LightEffect.Static, "#102030");
        var o = new OutputState { RumbleLeft = 9, LeftTrigger = TriggerEffect.Off };
        var ch = new LightingEngine.Channel();
        e.Apply(0, default, ref ch, ref o);
        Assert.Equal(9, o.RumbleLeft);
        Assert.Equal(0x05, o.LeftTrigger[0]);
        Assert.Equal((0x10, 0x20, 0x30), (o.LightbarR, o.LightbarG, o.LightbarB));
    }

    [Fact]
    public void AnimatedApplyDoesNotAllocate()
    {
        var engines = LightingScenes.All.Select(s => new LightingEngine(new LightingSettings
        {
            Effect = s.Effect,
            Colors = [.. s.Colors],
            Speed = s.Speed,
            PlayerLeds = PlayerLedMode.Scanner,
        }.ToParams())).ToArray();
        var input = new ControllerState { BatteryPercent = 40, Charging = ChargingState.Charging, Buttons = Buttons.Cross, R2 = 100 };
        var ch = new LightingEngine.Channel();
        var o = OutputState.Default;
        foreach (var e in engines) e.Apply(0, input, ref ch, ref o); // warm up

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 2000; i++)
            foreach (var e in engines) e.Apply(i / 60.0, input, ref ch, ref o);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ScenesAreValid()
    {
        Assert.Equal(LightingScenes.All.Count, LightingScenes.All.Select(s => s.Id).Distinct().Count());
        foreach (var s in LightingScenes.All)
        {
            Assert.True(s.Colors.Count <= LightPalette.Capacity, s.Id);
            foreach (var c in s.Colors) Rgb.Parse(c);
            Assert.InRange(s.Speed, 0.25, 3);
        }
    }

    [Fact]
    public void SettingsSkipBadColoursAndClampValues()
    {
        var p = new LightingSettings { Colors = ["#FF0000", "nope", "#00FF00", "#1", "#0000FF", "#FFFFFF", "#000000"], Speed = 99, Brightness = 300 }.ToParams();
        Assert.Equal(4, p.ColorCount);
        Assert.Equal(new Rgb(0, 255, 0), p.Colors[1]);
        Assert.Equal(3f, p.Speed);
        Assert.Equal(100, p.Brightness);
    }

    [Fact]
    public void LightingSurvivesSaveAndLoadInAProfile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sb-light-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SenseBridge.Profiles.ProfileStore(dir);
            store.Save("default", new SenseBridge.Profiles.Profile
            {
                Lighting = new LightingSettings { Scene = "aurora", Effect = LightEffect.Aurora, Colors = ["#00FFC8"], PlayerLeds = PlayerLedMode.Wave },
            });
            Assert.Contains("\"effect\": \"Aurora\"", File.ReadAllText(store.PathOf("default")), StringComparison.Ordinal);
            Assert.True(new SenseBridge.Profiles.ProfileStore(dir).TryLoad("default", out var profile));
            var loaded = profile.Lighting;
            Assert.Equal(LightEffect.Aurora, loaded.Effect);
            Assert.Equal(PlayerLedMode.Wave, loaded.PlayerLeds);
            Assert.Equal(["#00FFC8"], loaded.Colors);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
