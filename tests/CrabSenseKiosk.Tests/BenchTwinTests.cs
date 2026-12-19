using CrabSenseKiosk.Services.WaterBench;
using Xunit;

namespace CrabSenseKiosk.Tests;

public class BenchTwinTests
{
    [Fact]
    public void BriefPulsesSurviveCoalescingAndDoNotRemainActive()
    {
        var source = new BenchTwinBuffer();
        var now = DateTimeOffset.UtcNow;
        source.Observe(true, "TWIN 1 0 1 2", now);
        Assert.Null(source.Read(now));
        source.Observe(false, "TWIN 1 0 1 0", now);
        source.Observe(true, "TWIN 1 2 1 2", now.AddMilliseconds(50));
        source.Observe(true, "TWIN 1 0 1 2", now.AddMilliseconds(200));
        source.Observe(false, "TWIN 1 4 1 0", now.AddMilliseconds(300));
        var live = source.Read(now.AddMilliseconds(320))!;
        Assert.Equal(4,live.Dosing);
        Assert.Equal(2,live.Vial);
        Assert.Contains(live.Recent, x => x.Local == 2);
        source.Observe(false, "TWIN 1 0 1 0", now.AddSeconds(1));
        Assert.Equal(0,source.Read(now.AddSeconds(1))!.Dosing);
        // Last master report arrived at +200 ms. A peer update can't refresh it.
        Assert.Null(source.Read(now.AddMilliseconds(2200)));
        source.Reset();
        Assert.Null(source.Read(now));
    }

    [Fact]
    public void RejectsReservedOutputsAndConflictingOrLostPeers()
    {
        var source = new BenchTwinBuffer();
        var now = DateTimeOffset.UtcNow;
        source.Observe(true, "TWIN 1 3 1 1", now);
        source.Observe(false, "TWIN 1 1 1 0", now);
        Assert.False(source.Read(now)!.Linked);
        source.Observe(false, "TWIN 1 0 0 0", now);
        Assert.False(source.Read(now)!.Linked);
        source.Observe(true, "TWIN 1 6 1 1", now);
        Assert.Null(source.Read(now));
        source.Observe(true, "TWIN 1 0 1 1", now);
        source.Observe(false, "TWIN 1 8 1 0", now);
        Assert.Null(source.Read(now));
    }
}
