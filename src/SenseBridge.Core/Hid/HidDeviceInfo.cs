namespace SenseBridge.Hid;

public enum HidBusType
{
    Unknown = 0,
    Usb = 1,
    Bluetooth = 2,
    I2c = 3,
    Spi = 4,
}

public sealed record HidDeviceInfo(
    string Path,
    ushort VendorId,
    ushort ProductId,
    string? SerialNumber,
    string? Manufacturer,
    string? Product,
    ushort UsagePage,
    ushort Usage,
    int InterfaceNumber,
    HidBusType BusType);
