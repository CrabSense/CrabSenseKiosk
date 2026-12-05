using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using Xunit;

namespace CrabSenseKiosk.Tests;
public sealed class SensorDiagnosticTests
{
    private const string Peer="001122334455";
    private static string Line(uint boot=1,uint seq=1,string peer=Peer)=>"SENSOR DIAG "+JsonSerializer.Serialize(new{
        schema=1,source="slave_adc1",peer,boot,sequence=seq,age_ms=100,ph_pin_mv=1385,tds_pin_mv=54,
        rtd_raw=27600,rtd_fault=0,ph=(double?)null,tds_ppm=(double?)null,temperature_c=(double?)null,calibrated=false});
    private static JsonElement View(SensorDiagnosticCache c,long now)=>JsonSerializer.SerializeToElement(c.Snapshot(now));
    [Fact] public void RawOnlyAndDuplicateDoesNotRenew()
    {
        var c=new SensorDiagnosticCache();c.Feed(Line(),Peer,1000);
        var e=View(c,1000);Assert.True(e.GetProperty("fresh").GetBoolean());Assert.Equal(1385,e.GetProperty("phPinMv").GetInt32());
        Assert.Equal(JsonValueKind.Null,e.GetProperty("temperatureC").ValueKind);
        c.Feed(Line(),Peer,3500);Assert.False(View(c,4000).GetProperty("fresh").GetBoolean());
    }
    [Fact] public void RejectsPeerAndRetiredBootAndClearsOnLoss()
    {
        var c=new SensorDiagnosticCache();c.Feed(Line(peer:"ffffffffffff"),Peer,0);Assert.False(View(c,0).GetProperty("fresh").GetBoolean());
        c.Feed(Line(),Peer,1);c.Feed(Line(2),Peer,2);Assert.True(View(c,2).GetProperty("fresh").GetBoolean());
        c.Feed(Line(1,2),Peer,3);Assert.False(View(c,3).GetProperty("fresh").GetBoolean());
        c.Feed(Line(2,2),Peer,4);Assert.True(View(c,4).GetProperty("fresh").GetBoolean());
        c.Feed("SENSOR DIAG {\"schema\":1,\"source\":\"slave_adc1\",\"link\":false,\"calibrated\":false}",Peer,5);
        Assert.False(View(c,5).GetProperty("fresh").GetBoolean());c.Reset();Assert.False(View(c,6).GetProperty("fresh").GetBoolean());
    }
}
