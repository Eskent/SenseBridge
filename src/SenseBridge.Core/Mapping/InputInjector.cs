using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SenseBridge.Profiles;

namespace SenseBridge.Mapping;

/// <summary>Keyboard and mouse output of the mapping engine. Called on a controller's read thread: no allocations.</summary>
public interface IInputInjector
{
    void Key(in KeyStroke key, bool down);

    void MouseButton(MouseAction button, bool down);

    /// <summary>Wheel notches: positive scrolls up.</summary>
    void Wheel(int notches);

    /// <summary>Relative pointer movement in pixels.</summary>
    void Move(int dx, int dy);
}

/// <summary>A key ready to send: virtual-key code, scan code and flags, resolved once when a profile is compiled.</summary>
public readonly record struct KeyStroke(ushort VirtualKey, ushort ScanCode, bool Extended, bool Media)
{
    /// <summary>
    /// Games that read raw input or DirectInput look at scan codes, so normal keys are sent by scan code (Windows
    /// derives the virtual key); media keys have no usable scan code and go by virtual key.
    /// </summary>
    public static KeyStroke From(in KeyCatalog.Key key) =>
        new(key.VirtualKey, OperatingSystem.IsWindows() && !key.Media ? SendInputInjector.ScanCodeOf(key.VirtualKey) : (ushort)0,
            key.Extended, key.Media);
}

/// <summary>
/// <c>SendInput</c> (user32). Windows does not let a normal process type into windows that run as administrator
/// (UIPI): such games do not get these keys, which the Mapping page says.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class SendInputInjector : IInputInjector
{
    private const uint InputMouse = 0, InputKeyboard = 1;
    private const uint KeyExtended = 0x0001, KeyUp = 0x0002, KeyScanCode = 0x0008;
    private const uint MouseMove = 0x0001, LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010,
        MiddleDown = 0x0020, MiddleUp = 0x0040, XDown = 0x0080, XUp = 0x0100, WheelFlag = 0x0800;
    private const int WheelDelta = 120;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial uint SendInput(uint count, Input* inputs, int size);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint code, uint mapType);

    /// <summary>The key's scan code in the current keyboard layout (0 when it has none).</summary>
    internal static ushort ScanCodeOf(ushort virtualKey) => (ushort)(MapVirtualKey(virtualKey, 4 /* MAPVK_VK_TO_VSC_EX */) & 0xFF);

    public unsafe void Key(in KeyStroke key, bool down)
    {
        Input input = default;
        input.Type = InputKeyboard;
        input.U.Keyboard.Vk = key.ScanCode != 0 ? (ushort)0 : key.VirtualKey;
        input.U.Keyboard.Scan = key.ScanCode;
        input.U.Keyboard.Flags = (key.ScanCode != 0 ? KeyScanCode : 0) | (key.Extended ? KeyExtended : 0) | (down ? 0 : KeyUp);
        SendInput(1, &input, sizeof(Input));
    }

    public unsafe void MouseButton(MouseAction button, bool down)
    {
        Input input = default;
        input.Type = InputMouse;
        (input.U.Mouse.Flags, input.U.Mouse.MouseData) = button switch
        {
            MouseAction.Left => (down ? LeftDown : LeftUp, 0u),
            MouseAction.Right => (down ? RightDown : RightUp, 0u),
            MouseAction.Middle => (down ? MiddleDown : MiddleUp, 0u),
            MouseAction.Back => (down ? XDown : XUp, 1u),
            MouseAction.Forward => (down ? XDown : XUp, 2u),
            _ => (0u, 0u),
        };
        if (input.U.Mouse.Flags != 0) SendInput(1, &input, sizeof(Input));
    }

    public unsafe void Wheel(int notches)
    {
        Input input = default;
        input.Type = InputMouse;
        input.U.Mouse.Flags = WheelFlag;
        input.U.Mouse.MouseData = unchecked((uint)(notches * WheelDelta));
        SendInput(1, &input, sizeof(Input));
    }

    public unsafe void Move(int dx, int dy)
    {
        Input input = default;
        input.Type = InputMouse;
        input.U.Mouse.Flags = MouseMove;
        input.U.Mouse.Dx = dx;
        input.U.Mouse.Dy = dy;
        SendInput(1, &input, sizeof(Input));
    }
}
