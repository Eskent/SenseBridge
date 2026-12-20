namespace SenseBridge.Protocol;

internal static class InputHelpers
{
    /// <summary>Hat switch 0..7 (N, NE, E, SE, S, SW, W, NW), 8+ = released. PROTOCOL.md §3.3.</summary>
    public static Buttons DecodeHat(int hat) => hat switch
    {
        0 => Buttons.DpadUp,
        1 => Buttons.DpadUp | Buttons.DpadRight,
        2 => Buttons.DpadRight,
        3 => Buttons.DpadDown | Buttons.DpadRight,
        4 => Buttons.DpadDown,
        5 => Buttons.DpadDown | Buttons.DpadLeft,
        6 => Buttons.DpadLeft,
        7 => Buttons.DpadUp | Buttons.DpadLeft,
        _ => Buttons.None,
    };

    /// <summary>Buttons bytes 0 and 1 share one layout on DualSense and DS4. PROTOCOL.md §3.3, §7.</summary>
    public static Buttons DecodeCommonButtons(byte b0, byte b1)
    {
        var b = DecodeHat(b0 & 0x0F);
        if ((b0 & 0x10) != 0) b |= Buttons.Square;
        if ((b0 & 0x20) != 0) b |= Buttons.Cross;
        if ((b0 & 0x40) != 0) b |= Buttons.Circle;
        if ((b0 & 0x80) != 0) b |= Buttons.Triangle;
        if ((b1 & 0x01) != 0) b |= Buttons.L1;
        if ((b1 & 0x02) != 0) b |= Buttons.R1;
        if ((b1 & 0x04) != 0) b |= Buttons.L2;
        if ((b1 & 0x08) != 0) b |= Buttons.R2;
        if ((b1 & 0x10) != 0) b |= Buttons.Create;
        if ((b1 & 0x20) != 0) b |= Buttons.Options;
        if ((b1 & 0x40) != 0) b |= Buttons.L3;
        if ((b1 & 0x80) != 0) b |= Buttons.R3;
        return b;
    }

    /// <summary>4-byte touch point. PROTOCOL.md §3.5.</summary>
    public static void DecodeTouch(ReadOnlySpan<byte> p, ref TouchPoint t)
    {
        t.Active = (p[0] & 0x80) == 0;
        t.Id = (byte)(p[0] & 0x7F);
        t.X = (ushort)(p[1] | ((p[2] & 0x0F) << 8));
        t.Y = (ushort)((p[2] >> 4) | (p[3] << 4));
    }

    /// <summary>MAC bytes are stored little-endian; display them most-significant first.</summary>
    public static string FormatMac(ReadOnlySpan<byte> littleEndian6) =>
        $"{littleEndian6[5]:X2}:{littleEndian6[4]:X2}:{littleEndian6[3]:X2}:{littleEndian6[2]:X2}:{littleEndian6[1]:X2}:{littleEndian6[0]:X2}";
}
