namespace SenseBridge.Virtual;

/// <summary>How SenseBridge marks the virtual controllers it serves, so it never reads them back as real ones.</summary>
public static class VirtualIds
{
    /// <summary>
    /// MAC of a virtual DualShock 4: 02 (locally administered, which no real pad uses), "SB", 00 00, pad number.
    /// The USB serial string is the same bytes in hex.
    /// </summary>
    public static byte[] Ds4Mac(int number) => [0x02, 0x53, 0x42, 0x00, 0x00, (byte)number];

    /// <summary>USB serial of a virtual DualSense: "SBV" and the pad number, so it is never read back as a real one.</summary>
    public static string DualSenseSerial(int number) => "SBV" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Serial prefix of our virtual pads ("025342…" DualShock 4, "SBX" Xbox 360, "SBV" DualSense).</summary>
    public static bool IsOurs(string? serial) =>
        serial is not null && (serial.StartsWith("025342", StringComparison.OrdinalIgnoreCase) ||
                               serial.StartsWith("SBX", StringComparison.Ordinal) ||
                               serial.StartsWith("SBV", StringComparison.Ordinal));
}
