using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using Xunit;

namespace CrabSenseKiosk.Tests;

public class SlaveWifiDiagnosticTests
{
    [Fact]
    public void OnlyPairedSlaveReportsWifiAndLossClearsDiagnosticsWithoutEnablingControl()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var options = new WaterBenchOptions { Enabled=true, WifiListenAddress="127.0.0.1",
                MasterHardwareId="111111111111", SlaveHardwareId="222222222222" };
            var session = new WaterBenchSession(options, new EvidenceSpool(root,1048576,100));
            var writes = new List<string>();
            JsonElement Wifi() => JsonSerializer.SerializeToElement(session.Snapshot()).GetProperty("slaveWifi");
            const string line="WB WIFI 1 222222222222 9 123 -65 201 3 1";
            session.Feed(false,line);
            session.Connected(writes.Add,writes.Add);
            session.Feed(true,line);
            session.Feed(false,line.Replace("222222222222","111111111111"));
            session.Feed(false,line.Replace("-65","600"));
            session.Feed(false,line+" extra");
            Assert.Equal(JsonValueKind.Null,Wifi().ValueKind);
            session.Feed(false,line);
            var wifi=Wifi();
            Assert.Equal("BROWNOUT",wifi.GetProperty("resetReason").GetString());
            Assert.Equal(123,wifi.GetProperty("uptimeSeconds").GetInt32());
            Assert.Equal(-65,wifi.GetProperty("rssiDbm").GetInt32());
            Assert.Equal(201,wifi.GetProperty("lastDisconnectCode").GetInt32());
            Assert.Equal(3,wifi.GetProperty("retryCount").GetInt32());
            Assert.Equal(1,wifi.GetProperty("lostIpCount").GetInt32());
            Assert.True(wifi.GetProperty("fresh").GetBoolean());
            session.Feed(false,"WB WIFI 1 malformed");
            Assert.Equal(9,Wifi().GetProperty("resetCode").GetInt32());
            Assert.False(JsonSerializer.SerializeToElement(session.Snapshot()).GetProperty("recoveryRequired").GetBoolean());
            Assert.Empty(writes);
            session.Disconnected(commissioningPeerLoss:true);
            Assert.Equal(JsonValueKind.Null,Wifi().ValueKind);
            Assert.False(session.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        }
        finally { if(Directory.Exists(root)) Directory.Delete(root,true); }
    }
}
