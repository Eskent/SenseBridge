using SenseBridge.Diagnostics;

namespace SenseBridge.Tests;

/// <summary>Runs alone, after the parallel tests: their threads and handles would blur the counts.</summary>
[CollectionDefinition("Soak", DisableParallelization = true)]
public sealed class SoakTests;

/// <summary>A controller plugged in and out a hundred times leaves nothing behind (CLI: <c>sensebridge soak</c>).</summary>
[Collection("Soak")]
public sealed class HotplugSoakTests
{
    [Fact]
    public void AHundredPlugsLeaveNoThreadsHandlesOrMemory()
    {
        var result = HotplugSoak.Run(TestSupport.DualSenseLog(), cycles: 100);
        Assert.False(result.Leaks, result.ToString());
    }
}
