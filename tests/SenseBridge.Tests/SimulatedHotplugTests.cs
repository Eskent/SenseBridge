using SenseBridge.Devices;
using SenseBridge.Hid;

namespace SenseBridge.Tests;

/// <summary>The simulated controller can be unplugged and plugged back, like a cable pulled mid-game.</summary>
public sealed class SimulatedHotplugTests
{
    [Fact]
    public void UnpluggedControllerDisconnectsAndComesBack()
    {
        var source = new SimulatedDeviceSource(TestSupport.DualSenseLog(), "pad-a");
        using var manager = new DeviceManager([source]);
        var connects = 0;
        var disconnects = 0;
        manager.Connected += _ => Interlocked.Increment(ref connects);
        manager.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);

        manager.Scan();
        Assert.Equal(1, connects);
        Assert.Single(manager.Sessions);

        source.Unplug();
        Assert.True(TestSupport.WaitUntil(() => Volatile.Read(ref disconnects) == 1));
        Assert.Empty(manager.Sessions);

        manager.Scan();
        Assert.Empty(manager.Sessions); // still unplugged

        source.Plug();
        manager.Scan();
        Assert.Equal(2, connects);
        Assert.Single(manager.Sessions);
    }

    [Fact]
    public void TwoSourcesAreTwoControllers()
    {
        var a = new SimulatedDeviceSource(TestSupport.DualSenseLog(), "pad-a");
        var b = new SimulatedDeviceSource(TestSupport.DualSenseLog(), "pad-b");
        using var manager = new DeviceManager([a, b]);
        manager.Scan();
        Assert.Equal(2, manager.Sessions.Count);

        b.Unplug();
        Assert.True(TestSupport.WaitUntil(() => manager.Sessions.Count == 1));
        Assert.Equal("sim://pad-a", manager.Sessions[0].Path);
    }

    [Fact]
    public void UnpluggedDeviceFailsLikeARealOne()
    {
        var source = new SimulatedDeviceSource(TestSupport.DualSenseLog(), "pad-a");
        using var device = source.Open(source.Enumerate()[0]);
        var buffer = new byte[64];
        Assert.True(device.Read(buffer, 100) > 0);

        source.Unplug();
        Assert.Throws<HidException>(() => device.Read(buffer, 100));
        Assert.Throws<HidException>(() => device.Write(buffer));
        Assert.Empty(source.Enumerate());
        Assert.Throws<HidException>(() => source.Open(new SimulatedDeviceSource(TestSupport.DualSenseLog(), "x").Enumerate()[0]));
    }
}
