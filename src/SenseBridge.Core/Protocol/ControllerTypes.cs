namespace SenseBridge.Protocol;

public enum ControllerKind
{
    DualSense,
    DualSenseEdge,
    DualShock4,
}

public enum Transport
{
    Usb,
    Bluetooth,
}

public enum ChargingState : byte
{
    Discharging,
    Charging,
    Full,
    Error,
    Unknown,
}

/// <summary>Known Sony IDs. PROTOCOL.md §1.</summary>
public static class SonyIds
{
    public const ushort Vendor = 0x054C;
    public const ushort DualSense = 0x0CE6;
    public const ushort DualSenseEdge = 0x0DF2;
    public const ushort DualShock4V1 = 0x05C4;
    public const ushort DualShock4V2 = 0x09CC;

    public static ControllerKind? KindOf(ushort productId) => productId switch
    {
        DualSense => ControllerKind.DualSense,
        DualSenseEdge => ControllerKind.DualSenseEdge,
        DualShock4V1 or DualShock4V2 => ControllerKind.DualShock4,
        _ => null,
    };
}

[Flags]
public enum Buttons : uint
{
    None = 0,
    Square = 1 << 0,
    Cross = 1 << 1,
    Circle = 1 << 2,
    Triangle = 1 << 3,
    L1 = 1 << 4,
    R1 = 1 << 5,
    L2 = 1 << 6,
    R2 = 1 << 7,
    Create = 1 << 8,   // "Share" on DS4
    Options = 1 << 9,
    L3 = 1 << 10,
    R3 = 1 << 11,
    PS = 1 << 12,
    Touchpad = 1 << 13,
    Mute = 1 << 14,
    DpadUp = 1 << 15,
    DpadRight = 1 << 16,
    DpadDown = 1 << 17,
    DpadLeft = 1 << 18,
    FnLeft = 1 << 19,      // Edge
    FnRight = 1 << 20,     // Edge
    PaddleLeft = 1 << 21,  // Edge
    PaddleRight = 1 << 22, // Edge
}
