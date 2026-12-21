using System.Diagnostics;
using SenseBridge.Mapping;
using SenseBridge.Profiles;
using SenseBridge.Protocol;

namespace SenseBridge.Tests;

/// <summary>The mapping engine (SPEC §10.7): remaps, keys and mouse, toggles, profile buttons, sticks and triggers.</summary>
public sealed class MappingTests
{
    private sealed class Recorder : IInputInjector
    {
        public List<string> Events { get; } = [];

        public void Key(in KeyStroke key, bool down) => Events.Add($"{(down ? "down" : "up")} {KeyCatalog.NameOf(key.VirtualKey)}");
        public void MouseButton(MouseAction button, bool down) => Events.Add($"{(down ? "down" : "up")} {button}");
        public void Wheel(int notches) => Events.Add($"wheel {notches}");
        public void Move(int dx, int dy) => Events.Add($"move {dx} {dy}");
    }

    private sealed class Switcher : IProfileSwitcher
    {
        public List<string> Requests { get; } = [];

        public void Request(ProfileRequest kind, string? profileId) => Requests.Add($"{kind} {profileId}");
    }

    private static ControllerState Neutral() => new()
    {
        LeftX = 128,
        LeftY = 128,
        RightX = 128,
        RightY = 128,
        Touch0 = new TouchPoint { Active = true, X = 100, Y = 200 },
        BatteryPercent = 70,
    };

    private static ControllerState With(Buttons buttons)
    {
        var s = Neutral();
        s.Buttons = buttons;
        return s;
    }

    private static CompiledProfile Compile(Action<Profile> setup)
    {
        var p = new Profile();
        setup(p);
        return CompiledProfile.Compile("test", p);
    }

    private static long _clock = 1;

    private static ControllerState Map(MappingEngine engine, CompiledProfile profile, ControllerState input, double ms = 4)
    {
        _clock += (long)(ms * Stopwatch.Frequency / 1000);
        var mapped = new ControllerState();
        engine.Map(profile, input, ref mapped, _clock);
        return mapped;
    }

    [Fact]
    public void AnEmptyProfileChangesNothing()
    {
        var profile = CompiledProfile.Compile("default", new Profile());
        Assert.True(profile.IsIdentity);
        var engine = new MappingEngine(new Recorder());
        var input = With(Buttons.Cross | Buttons.L1 | Buttons.Touchpad);
        input.LeftX = 3;
        input.LeftY = 250;
        input.RightX = 200;
        input.L2 = 100;

        var mapped = Map(engine, profile, input);

        Assert.Equal(input.LeftX, mapped.LeftX);
        Assert.Equal(input.LeftY, mapped.LeftY);
        Assert.Equal(input.RightX, mapped.RightX);
        Assert.Equal(input.L2, mapped.L2);
        Assert.Equal(Buttons.Cross | Buttons.L1 | Buttons.Touchpad | Buttons.L2, mapped.Buttons);
        Assert.Equal(input.Touch0.X, mapped.Touch0.X); // touch, motion and battery pass through for a DualShock 4
        Assert.Equal(70, mapped.BatteryPercent);
    }

    [Fact]
    public void AButtonCanBecomeAnother()
    {
        var profile = Compile(p => p.Buttons["Cross"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "Circle" });
        var engine = new MappingEngine(new Recorder());

        var mapped = Map(engine, profile, With(Buttons.Cross | Buttons.Square));

        Assert.Equal(Buttons.Circle | Buttons.Square, mapped.Buttons);
    }

    [Fact]
    public void ADisabledButtonDoesNothing()
    {
        var profile = Compile(p => p.Buttons["PS"] = new ButtonMapping { Action = MapAction.Disabled });
        var mapped = Map(new MappingEngine(new Recorder()), profile, With(Buttons.PS));
        Assert.Equal(Buttons.None, mapped.Buttons);
    }

    [Fact]
    public void ToggleStaysOnUntilPressedAgain()
    {
        var profile = Compile(p => p.Buttons["L3"] = new ButtonMapping
        {
            Action = MapAction.Gamepad,
            Button = "L3",
            Activation = Activation.Toggle,
        });
        var engine = new MappingEngine(new Recorder());

        Assert.Equal(Buttons.L3, Map(engine, profile, With(Buttons.L3)).Buttons);
        Assert.Equal(Buttons.L3, Map(engine, profile, With(Buttons.None)).Buttons);
        Assert.Equal(Buttons.None, Map(engine, profile, With(Buttons.L3)).Buttons);
        Assert.Equal(Buttons.None, Map(engine, profile, With(Buttons.None)).Buttons);
    }

    [Fact]
    public void KeysGoDownInOrderAndUpInReverse()
    {
        var profile = Compile(p => p.Buttons["Triangle"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["LeftCtrl", "LeftShift", "Escape"] });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        Map(engine, profile, With(Buttons.Triangle));
        Map(engine, profile, With(Buttons.Triangle));
        Map(engine, profile, With(Buttons.None));

        Assert.Equal(["down LeftCtrl", "down LeftShift", "down Escape", "up Escape", "up LeftShift", "up LeftCtrl"], output.Events);
    }

    [Fact]
    public void UnknownNamesInAFileAreSkipped()
    {
        var profile = Compile(p =>
        {
            p.Buttons["Cross"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["NoSuchKey", "W"] };
            p.Buttons["Banana"] = new ButtonMapping { Action = MapAction.Disabled };
            p.Buttons["Circle"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "Banana" };
            p.Buttons["Square"] = new ButtonMapping { Action = MapAction.Profile, Profile = "../../evil" };
        });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        var mapped = Map(engine, profile, With(Buttons.Cross | Buttons.Circle | Buttons.Square));

        Assert.Equal(["down W"], output.Events);
        Assert.Equal(Buttons.Circle | Buttons.Square, mapped.Buttons); // unusable bindings act as unchanged
    }

    [Fact]
    public void ASwitchReleasesEverythingAndIgnoresHeldControlsUntilLetGo()
    {
        var a = Compile(p => p.Buttons["Cross"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["Space"] });
        var b = Compile(p => p.Buttons["Cross"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["E"] });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        Map(engine, a, With(Buttons.Cross));
        Map(engine, b, With(Buttons.Cross)); // switched while held: Space is let go, E waits
        Map(engine, b, With(Buttons.Cross));
        Map(engine, b, With(Buttons.None));
        Map(engine, b, With(Buttons.Cross));

        Assert.Equal(["down Space", "up Space", "down E"], output.Events);
    }

    [Fact]
    public void ReleaseAllLetsGoOfKeysAndMouseButtons()
    {
        var profile = Compile(p =>
        {
            p.Buttons["R1"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["W"] };
            p.Buttons["R2"] = new ButtonMapping { Action = MapAction.Mouse, Mouse = MouseAction.Left };
        });
        var output = new Recorder();
        var engine = new MappingEngine(output);
        var held = With(Buttons.R1);
        held.R2 = 255;

        Map(engine, profile, held);
        engine.ReleaseAll();

        Assert.Equal(["down W", "down Left", "up W", "up Left"], output.Events);
    }

    [Fact]
    public void TheWheelTurnsOncePerPressThenRepeatsWhileHeld()
    {
        var profile = Compile(p => p.Buttons["DpadDown"] = new ButtonMapping { Action = MapAction.Mouse, Mouse = MouseAction.WheelDown });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        Map(engine, profile, With(Buttons.DpadDown));
        for (var i = 0; i < 50; i++) Map(engine, profile, With(Buttons.DpadDown), ms: 4); // 200 ms: before the repeat delay
        Assert.Single(output.Events);
        for (var i = 0; i < 100; i++) Map(engine, profile, With(Buttons.DpadDown), ms: 4); // 400 ms more: repeats
        Assert.InRange(output.Events.Count, 3, 6);
        Assert.All(output.Events, e => Assert.Equal("wheel -1", e));
    }

    [Fact]
    public void ProfileButtonsAskForSwitches()
    {
        var profile = Compile(p =>
        {
            p.Buttons["PaddleLeft"] = new ButtonMapping { Action = MapAction.Profile, Profile = "racing" };
            p.Buttons["PaddleRight"] = new ButtonMapping { Action = MapAction.Profile, Profile = "menu", Activation = Activation.Toggle };
        });
        var switcher = new Switcher();
        var engine = new MappingEngine(new Recorder(), switcher);

        Map(engine, profile, With(Buttons.PaddleLeft));
        // The temporary profile is active now; its own buttons do not matter for going back.
        Map(engine, CompiledProfile.Identity, With(Buttons.PaddleLeft));
        Map(engine, CompiledProfile.Identity, With(Buttons.None));
        Map(engine, profile, With(Buttons.None)); // back in the first profile
        Map(engine, profile, With(Buttons.PaddleRight));

        Assert.Equal(["HoldBegin racing", "HoldEnd ", "Switch menu"], switcher.Requests);
    }

    [Fact]
    public void TriggersHaveDeadZonesAndAPressPoint()
    {
        var profile = Compile(p =>
        {
            p.LeftTrigger = new TriggerMapping { DeadZone = 0.2, OuterDeadZone = 0.2 };
            p.Buttons["L2"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["Q"] };
            p.Buttons["R2"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "L2" };
        });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        var light = Neutral();
        light.L2 = 40; // inside the 20 % dead zone
        light.R2 = 128;
        var mapped = Map(engine, profile, light);
        Assert.Empty(output.Events);
        Assert.Equal(128, mapped.L2); // R2's travel moved onto L2
        Assert.Equal(0, mapped.R2);

        var full = Neutral();
        full.L2 = 210; // past the outer dead zone
        Map(engine, profile, full);
        Assert.Equal(["down Q"], output.Events);
    }

    [Fact]
    public void ATriggerPassesItsTravelThroughItsDeadZones()
    {
        var profile = Compile(p => p.RightTrigger = new TriggerMapping { DeadZone = 0.1, OuterDeadZone = 0.1 });
        var engine = new MappingEngine(new Recorder());
        var s = Neutral();

        s.R2 = 20;
        Assert.Equal(0, Map(engine, profile, s).R2);
        s.R2 = 128;
        Assert.InRange(Map(engine, profile, s).R2, 125, 131);
        s.R2 = 235;
        Assert.Equal(255, Map(engine, profile, s).R2);
    }

    [Fact]
    public void StickDeadZonesCurveAndInversion()
    {
        var radial = new StickMapping { DeadZone = 0.2, OuterDeadZone = 0.1 };
        StickMath.Shape(radial, 128 + 20, 128, out var x, out var y); // ~16 % travel: inside
        Assert.Equal(0, x);
        Assert.Equal(0, y);
        StickMath.Shape(radial, 255, 128, out x, out _); // past the outer edge: full
        Assert.Equal(1, x, 3);

        var curved = new StickMapping { Curve = 2 };
        StickMath.Shape(curved, (byte)(128 + 64), 128, out x, out _); // half travel, squared
        Assert.InRange(x, 0.24f, 0.27f);

        var inverted = new StickMapping { InvertY = true };
        StickMath.Shape(inverted, 128, 0, out _, out y);
        Assert.Equal(1, y, 3);

        var axial = new StickMapping { DeadZone = 0.3, Shape = DeadZoneShape.Axial };
        StickMath.Shape(axial, 255, (byte)(128 + 30), out x, out y); // y inside its own axis dead zone
        Assert.Equal(0, y);
        Assert.Equal(1, x, 3);
    }

    [Fact]
    public void SticksCanSwapGoToTheDpadOrMoveThePointer()
    {
        var output = new Recorder();
        var engine = new MappingEngine(output);
        var swap = Compile(p =>
        {
            p.LeftStick = new StickMapping { Output = StickOutput.RightStick };
            p.RightStick = new StickMapping { Output = StickOutput.Dpad };
        });
        var s = Neutral();
        s.LeftX = 255;
        s.RightY = 0;
        var mapped = Map(engine, swap, s);
        Assert.Equal(128, mapped.LeftX);
        Assert.Equal(255, mapped.RightX);
        Assert.Equal(Buttons.DpadUp, mapped.Buttons);

        var mouse = Compile(p => p.RightStick = new StickMapping { Output = StickOutput.Mouse, MouseSpeed = 1000 });
        s = Neutral();
        s.RightX = 255;
        Map(engine, mouse, s);
        for (var i = 0; i < 25; i++) Map(engine, mouse, s, ms: 4); // 100 ms at full tilt, 1000 px/s
        var moved = output.Events.Where(e => e.StartsWith("move", StringComparison.Ordinal))
            .Sum(e => int.Parse(e.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.InRange(moved, 95, 105);
    }

    [Fact]
    public void MappingAllocatesNothing()
    {
        var profile = Compile(p =>
        {
            p.Buttons["Cross"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "Circle" };
            p.Buttons["R1"] = new ButtonMapping { Action = MapAction.Keys, Keys = ["LeftShift", "W"] };
            p.Buttons["L3"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "L3", Activation = Activation.Toggle };
            p.Buttons["DpadDown"] = new ButtonMapping { Action = MapAction.Mouse, Mouse = MouseAction.WheelDown };
            p.LeftStick = new StickMapping { DeadZone = 0.1, Curve = 1.6 };
            p.RightStick = new StickMapping { Output = StickOutput.Mouse };
            p.LeftTrigger = new TriggerMapping { DeadZone = 0.1 };
            p.Gyro = new GyroMapping { Output = GyroOutput.Mouse, Activation = GyroActivation.Toggle, Button = "R2", Acceleration = 1 };
            p.Touchpad = new TouchpadMapping { Mode = TouchpadMode.Mouse };
            p.Macros =
            [
                new Macro
                {
                    Id = "m",
                    RepeatWhileHeld = true,
                    Steps =
                    [
                        new MacroStep { Kind = MacroStepKind.KeyDown, Key = "Q" },
                        new MacroStep { Kind = MacroStepKind.Wait, Ms = 5 },
                        new MacroStep { Kind = MacroStepKind.KeyUp, Key = "Q" },
                    ],
                },
            ];
            p.Buttons["Square"] = new ButtonMapping { Action = MapAction.Macro, Macro = "m" };
        });
        var engine = new MappingEngine(new NullInjector(), new NullSwitcher());
        var states = new ControllerState[4];
        for (var i = 0; i < states.Length; i++)
        {
            states[i] = Neutral();
            states[i].Buttons = (i & 1) == 0 ? Buttons.Cross | Buttons.R1 | Buttons.L3 | Buttons.DpadDown | Buttons.Square | Buttons.Touchpad : Buttons.None;
            states[i].Gyro = new Vector3S { X = 10 * i, Y = -20 * i };
            states[i].R2 = (byte)(i * 80);
            states[i].Touch0 = new TouchPoint { Active = i < 3, Id = 1, X = (ushort)(400 * i), Y = (ushort)(100 * i) };
            states[i].LeftX = (byte)(60 * i);
            states[i].RightY = (byte)(255 - 50 * i);
            states[i].L2 = (byte)(70 * i);
        }
        var mapped = new ControllerState();
        long t = 1;
        for (var i = 0; i < 200; i++) engine.Map(profile, states[i % 4], ref mapped, t += 40_000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20_000; i++) engine.Map(profile, states[i % 4], ref mapped, t += 40_000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private sealed class NullInjector : IInputInjector
    {
        public void Key(in KeyStroke key, bool down) { }
        public void MouseButton(MouseAction button, bool down) { }
        public void Wheel(int notches) { }
        public void Move(int dx, int dy) { }
    }

    private sealed class NullSwitcher : IProfileSwitcher
    {
        public void Request(ProfileRequest kind, string? profileId) { }
    }

    // ── Gyro, touchpad, macros ─────────────────────────────────────────────

    [Fact]
    public void TurningMovesThePointerOnlyWhileTheButtonIsHeld()
    {
        var profile = Compile(p => p.Gyro = new GyroMapping
        {
            Output = GyroOutput.Mouse,
            Activation = GyroActivation.WhileHeld,
            Button = "L2",
            Sensitivity = 10,
            DeadZone = 1,
        });
        var output = new Recorder();
        var engine = new MappingEngine(output);
        var turning = Neutral();
        turning.Gyro = new Vector3S { Y = 50 }; // turning left at 50 deg/s

        for (var i = 0; i < 25; i++) Map(engine, profile, turning); // not held: nothing
        Assert.Empty(output.Events);

        turning.L2 = 255;
        for (var i = 0; i < 25; i++) Map(engine, profile, turning); // 100 ms at 50 deg/s and 10 px/deg: 50 px left
        var dx = output.Events.Sum(e => int.Parse(e.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.InRange(dx, -52, -46);

        output.Events.Clear();
        var drift = Neutral();
        drift.L2 = 255;
        drift.Gyro = new Vector3S { Y = 0.6f, X = 0.3f }; // inside the dead zone
        for (var i = 0; i < 50; i++) Map(engine, profile, drift);
        Assert.Empty(output.Events);
    }

    [Fact]
    public void GyroOnAStickAddsToIt()
    {
        var profile = Compile(p => p.Gyro = new GyroMapping { Output = GyroOutput.RightStick, Sensitivity = 10 });
        var s = Neutral();
        s.Gyro = new Vector3S { X = 15 }; // tilting up: 150 of 300, half a stick up
        var mapped = Map(new MappingEngine(new Recorder()), profile, s);
        Assert.InRange(mapped.RightY, 60, 68);
        Assert.Equal(128, mapped.RightX);
    }

    [Fact]
    public void TheTouchpadCanBeAMouse()
    {
        var profile = Compile(p => p.Touchpad = new TouchpadMapping { Mode = TouchpadMode.Mouse, Sensitivity = 0.5 });
        var output = new Recorder();
        var engine = new MappingEngine(output);
        var s = Neutral();
        s.Touch0 = new TouchPoint { Active = true, Id = 3, X = 1000, Y = 500 };
        Map(engine, profile, s);
        s.Touch0.X = 1100;
        s.Touch0.Y = 460;
        Map(engine, profile, s);
        Assert.Equal(["move 50 -20"], output.Events);

        s.Buttons = Buttons.Touchpad;
        var mapped = Map(engine, profile, s);
        Assert.Equal(Buttons.None, mapped.Buttons & Buttons.Touchpad); // the game does not get the click too
        s.Buttons = Buttons.None;
        Map(engine, profile, s);
        Assert.Equal(["move 50 -20", "down Left", "up Left"], output.Events);
    }

    [Fact]
    public void ATouchpadClickDoesWhatItsZoneSays()
    {
        var profile = Compile(p => p.Touchpad = new TouchpadMapping
        {
            Mode = TouchpadMode.Zones,
            Zones = { ["Left"] = new ButtonMapping { Action = MapAction.Gamepad, Button = "Create" } },
        });
        var engine = new MappingEngine(new Recorder());
        var s = Neutral();
        s.Buttons = Buttons.Touchpad;
        s.Touch0 = new TouchPoint { Active = true, X = 300, Y = 500 };
        Assert.Equal(Buttons.Create, Map(engine, profile, s).Buttons);

        s.Buttons = Buttons.None;
        Map(engine, profile, s);
        s.Buttons = Buttons.Touchpad;
        s.Touch0.X = 1500; // the right half has no action: it stays a touchpad click
        Assert.Equal(Buttons.Touchpad, Map(engine, profile, s).Buttons);
    }

    [Fact]
    public void AMacroPlaysItsStepsWithPausesAndLetsGo()
    {
        var profile = Compile(p =>
        {
            p.Macros =
            [
                new Macro
                {
                    Id = "m1",
                    Steps =
                    [
                        new MacroStep { Kind = MacroStepKind.KeyDown, Key = "LeftShift" },
                        new MacroStep { Kind = MacroStepKind.KeyDown, Key = "A" },
                        new MacroStep { Kind = MacroStepKind.KeyUp, Key = "A" },
                        new MacroStep { Kind = MacroStepKind.Wait, Ms = 20 },
                        new MacroStep { Kind = MacroStepKind.PadDown, Button = "Cross" },
                        new MacroStep { Kind = MacroStepKind.Wait, Ms = 20 },
                    ],
                },
            ];
            p.Buttons["R3"] = new ButtonMapping { Action = MapAction.Macro, Macro = "m1" };
        });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        Map(engine, profile, With(Buttons.R3));
        Assert.Equal(["down LeftShift", "down A", "up A"], output.Events);
        var cross = false;
        for (var i = 0; i < 20; i++) cross |= (Map(engine, profile, With(Buttons.None)).Buttons & Buttons.Cross) != 0;

        Assert.True(cross); // the gamepad press showed up after the pause
        Assert.Equal(["down LeftShift", "down A", "up A", "up LeftShift"], output.Events); // Shift let go at the end
        Assert.Equal(Buttons.None, Map(engine, profile, With(Buttons.None)).Buttons);
    }

    [Fact]
    public void ARepeatingMacroStopsWhenLetGo()
    {
        var profile = Compile(p =>
        {
            p.Macros =
            [
                new Macro
                {
                    Id = "spam",
                    RepeatWhileHeld = true,
                    Steps = [new MacroStep { Kind = MacroStepKind.Wheel, Mouse = MouseAction.WheelUp }, new MacroStep { Kind = MacroStepKind.Wait, Ms = 8 }],
                },
            ];
            p.Buttons["L1"] = new ButtonMapping { Action = MapAction.Macro, Macro = "spam" };
        });
        var output = new Recorder();
        var engine = new MappingEngine(output);

        for (var i = 0; i < 25; i++) Map(engine, profile, With(Buttons.L1)); // 100 ms
        var whileHeld = output.Events.Count;
        for (var i = 0; i < 25; i++) Map(engine, profile, With(Buttons.None));

        Assert.InRange(whileHeld, 8, 14);
        Assert.InRange(output.Events.Count - whileHeld, 0, 1); // at most the round already under way
    }

    [Fact]
    public void KeyCatalogKnowsNamesCodesAndCaptions()
    {
        Assert.True(KeyCatalog.TryGet("ctrl", out var ctrl));
        Assert.Equal("LeftCtrl", ctrl.Name);
        Assert.Equal("W", KeyCatalog.NameOf(0x57));
        Assert.Equal("PageUp", KeyCatalog.NameOf(0x21));
        Assert.Null(KeyCatalog.NameOf(0xFF));
        Assert.Equal("PgUp", KeyCatalog.Caption("PageUp"));
        Assert.Equal("Num 5", KeyCatalog.Caption("NumPad5"));
        Assert.Equal(KeyCatalog.All.Count, KeyCatalog.All.Select(k => k.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
