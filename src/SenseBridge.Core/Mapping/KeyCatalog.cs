using System.Collections.Frozen;

namespace SenseBridge.Mapping;

/// <summary>
/// Keyboard keys a profile can press, by the names profile files use ("LeftCtrl", "W", "F5"), with their Windows
/// virtual-key codes. Names stay in English in files and on keycaps, as printed on keyboards.
/// </summary>
public static class KeyCatalog
{
    public readonly record struct Key(string Name, ushort VirtualKey, bool Extended, bool Media);

    public static IReadOnlyList<Key> All { get; } = Build();

    private static readonly FrozenDictionary<string, Key> ByName =
        All.ToFrozenDictionary(k => k.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>
    {
        ["Ctrl"] = "LeftCtrl",
        ["Control"] = "LeftCtrl",
        ["Shift"] = "LeftShift",
        ["Alt"] = "LeftAlt",
        ["Win"] = "LeftWin",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<ushort, Key> ByCode =
        All.GroupBy(k => k.VirtualKey).ToFrozenDictionary(g => g.Key, g => g.First());

    public static bool TryGet(string name, out Key key)
    {
        // Plain modifier names mean the left key.
        if (Aliases.TryGetValue(name, out var alias)) name = alias;
        return ByName.TryGetValue(name, out key);
    }

    /// <summary>The name of a virtual-key code (from the window's key capture), or null for keys a profile cannot press.</summary>
    public static string? NameOf(int virtualKey) =>
        virtualKey is > 0 and <= ushort.MaxValue && ByCode.TryGetValue((ushort)virtualKey, out var key) ? key.Name : null;

    /// <summary>Modifiers go first in a combination, in this order, so "Ctrl + Shift + Esc" always reads the same.</summary>
    public static int ModifierRank(string name) => name switch
    {
        "LeftCtrl" or "RightCtrl" => 0,
        "LeftShift" or "RightShift" => 1,
        "LeftAlt" or "RightAlt" => 2,
        "LeftWin" or "RightWin" => 3,
        _ => 4,
    };

    /// <summary>Short keycap text: "Ctrl", "PgUp", "Num 5".</summary>
    public static string Caption(string name) => name switch
    {
        "LeftCtrl" or "RightCtrl" => "Ctrl",
        "LeftShift" or "RightShift" => "Shift",
        "LeftAlt" => "Alt",
        "RightAlt" => "AltGr",
        "LeftWin" or "RightWin" => "Win",
        "Escape" => "Esc",
        "PageUp" => "PgUp",
        "PageDown" => "PgDn",
        "Delete" => "Del",
        "Insert" => "Ins",
        "PrintScreen" => "PrtSc",
        "Backspace" => "⌫",
        "Up" => "↑",
        "Down" => "↓",
        "Left" => "←",
        "Right" => "→",
        "Minus" => "-",
        "Equals" => "=",
        "LeftBracket" => "[",
        "RightBracket" => "]",
        "Backslash" => "\\",
        "Semicolon" => ";",
        "Quote" => "'",
        "Comma" => ",",
        "Period" => ".",
        "Slash" => "/",
        "Grave" => "`",
        "Multiply" => "Num *",
        "Add" => "Num +",
        "Subtract" => "Num -",
        "Divide" => "Num /",
        "Decimal" => "Num .",
        _ when name.StartsWith("NumPad", StringComparison.Ordinal) => "Num " + name[6..],
        _ => name,
    };

    private static List<Key> Build()
    {
        var keys = new List<Key>();
        void Add(string name, int vk, bool extended = false, bool media = false) => keys.Add(new Key(name, (ushort)vk, extended, media));

        for (var c = 'A'; c <= 'Z'; c++) Add(c.ToString(), c);
        for (var d = 0; d <= 9; d++) Add(d.ToString(System.Globalization.CultureInfo.InvariantCulture), '0' + d);
        for (var f = 1; f <= 24; f++) Add("F" + f.ToString(System.Globalization.CultureInfo.InvariantCulture), 0x70 + f - 1);

        Add("Space", 0x20);
        Add("Enter", 0x0D);
        Add("Escape", 0x1B);
        Add("Tab", 0x09);
        Add("Backspace", 0x08);
        Add("CapsLock", 0x14);
        Add("LeftShift", 0xA0);
        Add("RightShift", 0xA1);
        Add("LeftCtrl", 0xA2);
        Add("RightCtrl", 0xA3, extended: true);
        Add("LeftAlt", 0xA4);
        Add("RightAlt", 0xA5, extended: true);
        Add("LeftWin", 0x5B, extended: true);
        Add("RightWin", 0x5C, extended: true);
        Add("Menu", 0x5D, extended: true);
        Add("Up", 0x26, extended: true);
        Add("Down", 0x28, extended: true);
        Add("Left", 0x25, extended: true);
        Add("Right", 0x27, extended: true);
        Add("Insert", 0x2D, extended: true);
        Add("Delete", 0x2E, extended: true);
        Add("Home", 0x24, extended: true);
        Add("End", 0x23, extended: true);
        Add("PageUp", 0x21, extended: true);
        Add("PageDown", 0x22, extended: true);
        Add("PrintScreen", 0x2C, extended: true);
        Add("ScrollLock", 0x91);
        Add("Pause", 0x13);
        Add("NumLock", 0x90, extended: true);
        for (var n = 0; n <= 9; n++) Add("NumPad" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), 0x60 + n);
        Add("Multiply", 0x6A);
        Add("Add", 0x6B);
        Add("Subtract", 0x6D);
        Add("Decimal", 0x6E);
        Add("Divide", 0x6F, extended: true);
        Add("Minus", 0xBD);
        Add("Equals", 0xBB);
        Add("LeftBracket", 0xDB);
        Add("RightBracket", 0xDD);
        Add("Backslash", 0xDC);
        Add("Semicolon", 0xBA);
        Add("Quote", 0xDE);
        Add("Comma", 0xBC);
        Add("Period", 0xBE);
        Add("Slash", 0xBF);
        Add("Grave", 0xC0);
        Add("VolumeMute", 0xAD, media: true);
        Add("VolumeDown", 0xAE, media: true);
        Add("VolumeUp", 0xAF, media: true);
        Add("MediaNext", 0xB0, media: true);
        Add("MediaPrevious", 0xB1, media: true);
        Add("MediaStop", 0xB2, media: true);
        Add("MediaPlayPause", 0xB3, media: true);
        return keys;
    }
}
