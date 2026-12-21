using System.Buffers.Binary;

namespace SenseBridge.Virtual;

/// <summary>Buttons of an Xbox 360 controller, as bits of its USB input report (XINPUT_GAMEPAD_* in xinput.h, plus Guide).</summary>
[Flags]
public enum XusbButtons : ushort
{
    None = 0,
    DpadUp = 0x0001,
    DpadDown = 0x0002,
    DpadLeft = 0x0004,
    DpadRight = 0x0008,
    Start = 0x0010,
    Back = 0x0020,
    LeftThumb = 0x0040,
    RightThumb = 0x0080,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    Guide = 0x0400,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
}

/// <summary>What a virtual Xbox 360 controller reports. Sticks are signed, up is positive (XInput convention).</summary>
public struct XusbState : IEquatable<XusbState>
{
    public XusbButtons Buttons;
    public byte LeftTrigger, RightTrigger;
    public short LeftX, LeftY, RightX, RightY;

    public readonly bool Equals(XusbState other) =>
        Buttons == other.Buttons && LeftTrigger == other.LeftTrigger && RightTrigger == other.RightTrigger &&
        LeftX == other.LeftX && LeftY == other.LeftY && RightX == other.RightX && RightY == other.RightY;

    public override readonly bool Equals(object? obj) => obj is XusbState other && Equals(other);

    public override readonly int GetHashCode() =>
        HashCode.Combine(Buttons, LeftTrigger, RightTrigger, LeftX, LeftY, RightX, RightY);

    public static bool operator ==(XusbState left, XusbState right) => left.Equals(right);

    public static bool operator !=(XusbState left, XusbState right) => !left.Equals(right);
}

/// <summary>
/// The wired Xbox 360 controller's interrupt reports (PROTOCOL.md "Virtual Xbox 360"; layout as in
/// <c>refs/dsz/crates/ds-proto/src/virtual_pad.rs</c>, MIT). In: 20 bytes. Out: rumble <c>00 08 00 large small</c>,
/// LED ring <c>01 03 pattern</c>.
/// </summary>
public static class XusbReport
{
    public const int InputLength = 20;

    /// <summary>Writes the 20-byte input report for <paramref name="state"/>. No allocations.</summary>
    public static void WriteInput(in XusbState state, Span<byte> report)
    {
        report = report[..InputLength];
        report.Clear();
        report[1] = InputLength;
        BinaryPrimitives.WriteUInt16LittleEndian(report[2..], (ushort)state.Buttons);
        report[4] = state.LeftTrigger;
        report[5] = state.RightTrigger;
        BinaryPrimitives.WriteInt16LittleEndian(report[6..], state.LeftX);
        BinaryPrimitives.WriteInt16LittleEndian(report[8..], state.LeftY);
        BinaryPrimitives.WriteInt16LittleEndian(report[10..], state.RightX);
        BinaryPrimitives.WriteInt16LittleEndian(report[12..], state.RightY);
    }

    /// <summary>A rumble command from the driver: large (left, low frequency) and small (right) motor, 0–255.</summary>
    public static bool TryParseRumble(ReadOnlySpan<byte> data, out byte large, out byte small)
    {
        large = small = 0;
        if (data.Length < 5 || data[0] != 0x00 || data[1] != 0x08) return false;
        large = data[3];
        small = data[4];
        return true;
    }

    /// <summary>An LED ring command: the pattern (0–15) Windows sets for the controller's player slot.</summary>
    public static bool TryParseLed(ReadOnlySpan<byte> data, out byte pattern)
    {
        pattern = 0;
        if (data.Length < 3 || data[0] != 0x01 || data[1] != 0x03) return false;
        pattern = data[2];
        return true;
    }

    /// <summary>XInput player slot 0–3 from a ring pattern (2–5 flash a quadrant, 6–9 light it), or -1.</summary>
    public static int PlayerFromLed(byte pattern) => pattern switch
    {
        >= 2 and <= 5 => pattern - 2,
        >= 6 and <= 9 => pattern - 6,
        _ => -1,
    };
}
