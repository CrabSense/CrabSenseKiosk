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
            session.ObserveWifiPong(true,"10.0.0.11");
            session.ObserveWifiPong(false,"10.0.0.12");
            var pair=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.Equal("10.0.0.11",pair.GetProperty("masterIpAddress").GetString());
            Assert.Equal("10.0.0.12",pair.GetProperty("slaveIpAddress").GetString());
            session.Disconnected(commissioningPeerLoss:true);
            session.CommissioningPeerOffline(masterLost);
            var partial=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.Equal(!masterLost,partial.GetProperty("masterOnline").GetBoolean());
            Assert.Equal(masterLost,partial.GetProperty("slaveOnline").GetBoolean());
            Assert.Equal(masterLost ? null : "10.0.0.11",partial.GetProperty("masterIpAddress").GetString());
            Assert.Equal(masterLost ? "10.0.0.12" : null,partial.GetProperty("slaveIpAddress").GetString());
            session.Connected(writes.Add,writes.Add);
            session.ObserveWifiPong(masterLost,"10.0.0.15");
            var rejoined=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
            Assert.Equal("10.0.0.15",rejoined.GetProperty(masterLost ? "masterIpAddress" : "slaveIpAddress").GetString());
            Assert.Null(rejoined.GetProperty(masterLost ? "slaveIpAddress" : "masterIpAddress").GetString());
            Assert.False(JsonSerializer.SerializeToElement(session.Snapshot()).GetProperty("recoveryRequired").GetBoolean());
            Assert.False(session.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
            Assert.Empty(writes);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealTlsPeerReconnectKeepsOtherSocketAlive(bool masterLost)
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var rsa=System.Security.Cryptography.RSA.Create(2048);
        var request=new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost",rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var pfx=Path.Combine(root,"test.pfx");
        File.WriteAllBytes(pfx,cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx,"test"));
        var reservation=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        reservation.Start(); var port=((System.Net.IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var options=new WaterBenchOptions{Enabled=true,WifiListenAddress="127.0.0.1",WifiPort=port,
            MasterHardwareId="111111111111",SlaveHardwareId="222222222222",
            WifiMasterKey=new string('a',64),WifiSlaveKey=new string('b',64),
            WifiCertificatePath=pfx,WifiCertificatePassword="test",EnableIndependentWifiHeartbeat=true};
        var session=new WaterBenchSession(options,new EvidenceSpool(root,1048576,100));
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var transport=new WaterBenchWifiTransport(options,session,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var running=transport.RunAsync(stop.Token);
        async Task<(System.Net.Sockets.TcpClient Tcp,System.Net.Security.SslStream Tls,StreamReader Reader)> Connect(bool master)
        {
            var tcp=new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync("127.0.0.1",port,stop.Token);
            var tls=new System.Net.Security.SslStream(tcp.GetStream(),false,(_,remote,_,_)=>remote?.GetCertHashString()==cert.GetCertHashString());
            await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions{TargetHost="localhost"},stop.Token);
            await tls.WriteAsync(Encoding.ASCII.GetBytes("WB1 "+(master?options.MasterHardwareId:options.SlaveHardwareId)+" "+(master?options.WifiMasterKey:options.WifiSlaveKey)+"\n"),stop.Token);
            var reader=new StreamReader(tls,Encoding.ASCII);
            Assert.Equal("WB READY",await reader.ReadLineAsync(stop.Token));
            return (tcp,tls,reader);
        }
        async Task Ping((System.Net.Sockets.TcpClient Tcp,System.Net.Security.SslStream Tls,StreamReader Reader) peer)
        {
            while(await peer.Reader.ReadLineAsync(stop.Token) is { } line)
            {
                if(line!="WB PING")continue;
                await peer.Tls.WriteAsync(Encoding.ASCII.GetBytes("WB PONG\n"),stop.Token);
                return;
            }
            throw new IOException("Surviving socket closed");
        }
        try
        {
            var master=await Connect(true); var slave=await Connect(false);
            using var masterTcp=master.Tcp; using var masterTls=master.Tls; using var masterReader=master.Reader;
            using var slaveTcp=slave.Tcp; using var slaveTls=slave.Tls; using var slaveReader=slave.Reader;
            await Ping(master); await Ping(slave);
            var lost=masterLost?master:slave; var survivor=masterLost?slave:master;
            lost.Tcp.Dispose();
            await Ping(survivor);
            var replacement=await Connect(masterLost);
            using var replacementTcp=replacement.Tcp; using var replacementTls=replacement.Tls; using var replacementReader=replacement.Reader;
            await Ping(replacement); await Ping(survivor);
            while (true)
            {
                var heartbeat=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
                if(heartbeat.GetProperty("masterOnline").GetBoolean() && heartbeat.GetProperty("slaveOnline").GetBoolean())
                {
                    Assert.Equal("127.0.0.1",heartbeat.GetProperty("masterIpAddress").GetString());
                    Assert.Equal("127.0.0.1",heartbeat.GetProperty("slaveIpAddress").GetString());
                    break;
                }
                await Task.Delay(10,stop.Token);
            }
            Assert.False(session.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        }
        finally
        {
            stop.Cancel();
            try { await running; } finally { Directory.Delete(root,true); }
        }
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
