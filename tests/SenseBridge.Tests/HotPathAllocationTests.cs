using SenseBridge.Diagnostics;
using SenseBridge.Protocol;
using SenseBridge.Protocol.DualSense;
using SenseBridge.Protocol.DualShock4;

namespace SenseBridge.Tests;

/// <summary>The reader/writer loops must not allocate (spec §4 "Realtime"). Measured per thread.</summary>
public class HotPathAllocationTests
{
    [Fact]
    public void DualSenseParseAndBuildDoNotAllocate()
    {
        var input = Convert.FromHexString(
            "3101807f00ff10f02a2882050000000000640038ff2c010000002000e040e201000003e8431f80000000000000000000000000000000" +
            "1701000000000000000000000000000000000000de33a957");
        var bt = new DualSenseProtocol(ControllerKind.DualSense, Transport.Bluetooth);
        var output = new byte[bt.OutputReportSize];
        var outState = OutputState.Default;
        var state = new ControllerState();
        var ring = new ReportRing();
        var rate = new RateCounter();

        // Warm up (JIT, static tables).
        for (var i = 0; i < 100; i++) Iteration();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) Iteration();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);

        void Iteration()
        {
            _ = bt.TryParseInput(input, ref state);
            ring.Add(ReportDirection.In, input);
            rate.Tick();
            bt.BuildOutput(outState, output);
            ring.Add(ReportDirection.Out, output);
        }
    }

    [Fact]
    public void DualShock4ParseAndBuildDoNotAllocate()
    {
        var usbIn = new byte[64];
        usbIn[0] = 0x01;
        var p = new DualShock4Protocol(Transport.Usb);
        var output = new byte[p.OutputReportSize];
        var outState = OutputState.Default;
        var state = new ControllerState();

        for (var i = 0; i < 100; i++) { _ = p.TryParseInput(usbIn, ref state); p.BuildOutput(outState, output); }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) { _ = p.TryParseInput(usbIn, ref state); p.BuildOutput(outState, output); }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
