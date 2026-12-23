using System.Globalization;
using System.Runtime.InteropServices;

namespace SenseBridge.Virtual;

/// <summary>What Windows reports through XInput (xinput1_4.dll, documented API): the check that a virtual Xbox 360
/// controller really reaches games.</summary>
public static partial class XInput
{
    private static readonly (ushort Bit, string Name)[] ButtonNames =
    [
        (0x1000, "A"), (0x2000, "B"), (0x4000, "X"), (0x8000, "Y"), (0x0100, "LB"), (0x0200, "RB"),
        (0x0020, "Back"), (0x0010, "Start"), (0x0040, "LS"), (0x0080, "RS"),
        (0x0001, "Up"), (0x0002, "Down"), (0x0004, "Left"), (0x0008, "Right"),
    ];

    /// <summary>XInput slots (1–4) with a controller connected.</summary>
    public static IReadOnlyList<int> ConnectedSlots() =>
        OperatingSystem.IsWindows() ? [.. Enumerable.Range(0, 4).Where(i => XInputGetState((uint)i, out _) == 0).Select(i => i + 1)] : [];

    public static string Describe(int slot)
    {
        if (XInputGetState((uint)slot, out var s) != 0) return "not connected";
        var g = s.Gamepad;
        var pressed = string.Join(' ', ButtonNames.Where(b => (g.Buttons & b.Bit) != 0).Select(b => b.Name));
        return string.Create(CultureInfo.InvariantCulture,
            $"[{(pressed.Length == 0 ? "-" : pressed)}] LT {g.LeftTrigger,3} RT {g.RightTrigger,3} L ({g.LeftX,6},{g.LeftY,6}) R ({g.RightX,6},{g.RightY,6})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Gamepad
    {
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint PacketNumber;
        public Gamepad Gamepad;
    }

    [LibraryImport("xinput1_4.dll")]
    private static partial uint XInputGetState(uint userIndex, out State state);
}
