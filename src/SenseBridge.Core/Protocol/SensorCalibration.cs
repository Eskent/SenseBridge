namespace SenseBridge.Protocol;

/// <summary>Per-axis linear calibration: value = (raw - Bias) * Numer / Denom. PROTOCOL.md §3.7.</summary>
public struct AxisCalibration
{
    public int Bias;
    public int Numer;
    public int Denom;

    public static AxisCalibration Identity => new() { Bias = 0, Numer = 1, Denom = 1 };

    public readonly float Apply(short raw) => (float)(raw - Bias) * Numer / Denom;
}

/// <summary>Gyro (X pitch, Y yaw, Z roll) and accel axes plus resolution in LSB per unit.</summary>
public struct SensorCalibration
{
    public const float DualSenseGyroResPerDegS = 1024f; // [LNX] DS_GYRO_RES_PER_DEG_S
    public const float DualSenseAccelResPerG = 8192f;   // [LNX] DS_ACC_RES_PER_G

    public AxisCalibration GyroX, GyroY, GyroZ;
    public AxisCalibration AccelX, AccelY, AccelZ;
    public bool IsCalibrated;

    /// <summary>
    /// Used when feature 0x05 is unavailable: raw gyro is about 16 LSB per deg/s (±2000 deg/s full scale),
    /// raw accel is already 8192 LSB per g. Approximate; PROTOCOL.md §3.7.
    /// </summary>
    public static SensorCalibration Nominal => new()
    {
        GyroX = NominalGyro,
        GyroY = NominalGyro,
        GyroZ = NominalGyro,
        AccelX = AxisCalibration.Identity,
        AccelY = AxisCalibration.Identity,
        AccelZ = AxisCalibration.Identity,
        IsCalibrated = false,
    };

    private static AxisCalibration NominalGyro => new() { Bias = 0, Numer = 1024, Denom = 16 };

    public readonly void Apply(ref ControllerState s)
    {
        s.Gyro.X = GyroX.Apply(s.GyroRawX) / DualSenseGyroResPerDegS;
        s.Gyro.Y = GyroY.Apply(s.GyroRawY) / DualSenseGyroResPerDegS;
        s.Gyro.Z = GyroZ.Apply(s.GyroRawZ) / DualSenseGyroResPerDegS;
        s.Accel.X = AccelX.Apply(s.AccelRawX) / DualSenseAccelResPerG;
        s.Accel.Y = AccelY.Apply(s.AccelRawY) / DualSenseAccelResPerG;
        s.Accel.Z = AccelZ.Apply(s.AccelRawZ) / DualSenseAccelResPerG;
    }
}
