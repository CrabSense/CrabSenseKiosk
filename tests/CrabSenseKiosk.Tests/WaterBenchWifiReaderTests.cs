using System.Text;
using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using Xunit;

namespace CrabSenseKiosk.Tests;

public class WaterBenchWifiReaderTests
{
    [Fact]
    public async Task RetainsPartialLineAcrossReadCancellation()
    {
        using var stream=new InterruptingStream();
        var reader=new WaterBenchWifiTransport.WifiLineReader(stream);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>reader.ReadAsync(100,CancellationToken.None));
        Assert.Equal("INVENTORY test",await reader.ReadAsync(100,CancellationToken.None));
        Assert.Equal("WB PONG",await reader.ReadAsync(100,CancellationToken.None));
    }
    [Fact]
    public void ReconnectKeepsInspectionAndDoesNotReplayCommands()
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        try
        {
            var options=new WaterBenchOptions{Enabled=true,WifiListenAddress="127.0.0.1",
                MasterHardwareId="111111111111",SlaveHardwareId="222222222222",EnableIndependentWifiHeartbeat=true};
            var session=new WaterBenchSession(options,new EvidenceSpool(root,1048576,100));
            var writes=new List<string>();
            session.Connected(writes.Add,writes.Add);
            Assert.True(session.NeedsWifiInventory(true));
            Assert.True(session.NeedsWifiInventory(false));
            session.ObserveWifiPong(true);
            var partial=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.True(partial.GetProperty("masterOnline").GetBoolean());
            Assert.False(partial.GetProperty("slaveOnline").GetBoolean());
            session.Disconnected();
            var lost=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.False(lost.GetProperty("masterOnline").GetBoolean());
            Assert.False(lost.GetProperty("slaveOnline").GetBoolean());
            session.Connected(writes.Add,writes.Add);
            session.ObserveWifiPong(false);
            var recovered=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.False(recovered.GetProperty("masterOnline").GetBoolean());
            Assert.True(recovered.GetProperty("slaveOnline").GetBoolean());
            Assert.True(JsonSerializer.SerializeToElement(session.Snapshot()).GetProperty("recoveryRequired").GetBoolean());
            Assert.False(session.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
            Assert.Empty(writes);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommissioningPeerLossPreservesSurvivorAndDisablesCommands(bool masterLost)
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        try
        {
            var options=new WaterBenchOptions{Enabled=true,WifiListenAddress="127.0.0.1",
                MasterHardwareId="111111111111",SlaveHardwareId="222222222222",EnableIndependentWifiHeartbeat=true};
            var session=new WaterBenchSession(options,new EvidenceSpool(root,1048576,100));
            var writes=new List<string>();
            session.Connected(writes.Add,writes.Add);
            session.ObserveWifiPong(true); session.ObserveWifiPong(false);
            session.Disconnected(commissioningPeerLoss:true);
            session.CommissioningPeerOffline(masterLost);
            var partial=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.Equal(!masterLost,partial.GetProperty("masterOnline").GetBoolean());
            Assert.Equal(masterLost,partial.GetProperty("slaveOnline").GetBoolean());
            session.Connected(writes.Add,writes.Add);
            Assert.False(JsonSerializer.SerializeToElement(session.Snapshot()).GetProperty("recoveryRequired").GetBoolean());
            Assert.False(session.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
            Assert.Empty(writes);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
    private sealed class InterruptingStream:MemoryStream
    {
        private int calls;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        {
            var call=++calls;
            if(call==2) return ValueTask.FromException<int>(new OperationCanceledException());
            var bytes=Encoding.ASCII.GetBytes(call==1?"INVEN":"TORY test\nWB PONG\n");
            bytes.AsMemory().CopyTo(buffer);
            return ValueTask.FromResult(bytes.Length);
        }
    }
}
