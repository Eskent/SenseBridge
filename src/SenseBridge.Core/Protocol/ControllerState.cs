namespace SenseBridge.Protocol;

public struct TouchPoint
{
    public bool Active;
    public byte Id;
    public ushort X;
    public ushort Y;
}

public struct Vector3S
{
    public float X, Y, Z;
}

/// <summary>Decoded input. Plain struct, copied by value, no allocations.</summary>
public struct ControllerState
{
    /// <summary>True while a BT controller still sends the reduced 0x01 report.</summary>
    public bool SimpleMode;

    public byte LeftX, LeftY, RightX, RightY;
    public byte L2, R2;
    public Buttons Buttons;
    public byte Sequence;

    /// <summary>Raw sensor values as sent by the controller.</summary>
    public short GyroRawX, GyroRawY, GyroRawZ;
    public short AccelRawX, AccelRawY, AccelRawZ;

    /// <summary>Calibrated angular velocity, deg/s (X pitch, Y yaw, Z roll).</summary>
    public Vector3S Gyro;

    /// <summary>Calibrated acceleration, g.</summary>
    public Vector3S Accel;

    public uint SensorTimestamp;

    public TouchPoint Touch0;
    public TouchPoint Touch1;

    public byte BatteryPercent;
    public ChargingState Charging;
    public bool HeadphonesConnected;
    public bool MicConnected;

    public readonly bool IsPressed(Buttons b) => (Buttons & b) != 0;
}
