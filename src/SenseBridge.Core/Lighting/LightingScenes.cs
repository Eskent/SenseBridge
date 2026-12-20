namespace SenseBridge.Lighting;

/// <summary>A ready-made lightbar look: effect, palette and speed. Brightness and the LEDs stay the user's.</summary>
public sealed record LightingScene(string Id, string Name, LightEffect Effect, IReadOnlyList<string> Colors, double Speed);

/// <summary>Built-in scenes shown on the Lighting page.</summary>
public static class LightingScenes
{
    /// <summary>Scene id used when the user edits a scene's effect or colours.</summary>
    public const string Custom = "custom";

    public static IReadOnlyList<LightingScene> All { get; } =
    [
        new("bridge", "Bridge Blue", LightEffect.Static, ["#1F4BFF"], 1),
        new("rainbow", "Rainbow", LightEffect.Rainbow, [], 1),
        new("neon", "Neon Pulse", LightEffect.Breathe, ["#FF2BD6", "#00E5FF"], 1.3),
        new("aurora", "Aurora", LightEffect.Aurora, ["#00FFC8", "#2BFF88", "#8A5CFF", "#2E6BFF"], 1),
        new("sunset", "Sunset", LightEffect.Flow, ["#FF5E3A", "#FF2A6D", "#8A2BE2"], 0.8),
        new("ocean", "Ocean", LightEffect.Flow, ["#00B4FF", "#0040FF", "#00FFD5"], 0.7),
        new("vapor", "Vaporwave", LightEffect.Flow, ["#FF71CE", "#01CDFE", "#B967FF"], 1),
        new("lava", "Lava", LightEffect.Aurora, ["#FF2000", "#FF7A00", "#FFC400", "#B00020"], 1.6),
        new("candle", "Candle", LightEffect.Candle, ["#FF5A00", "#FFB020"], 1),
        new("heartbeat", "Heartbeat", LightEffect.Heartbeat, ["#FF1744", "#2A0008"], 1),
        new("toxic", "Toxic", LightEffect.Breathe, ["#7CFF00", "#00FF6A"], 1.5),
        new("reactive", "Reactive", LightEffect.Reactive, ["#3050FF", "#FFFFFF"], 1),
        new("battery", "Battery", LightEffect.Battery, [], 1),
        new("off", "Off", LightEffect.Off, [], 1),
    ];

    public static LightingScene? Find(string? id) => All.FirstOrDefault(s => s.Id == id);
}
