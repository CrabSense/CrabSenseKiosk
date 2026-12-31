using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using Xunit;

namespace CrabSenseKiosk.Tests;
public sealed class BenchRecoveryTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
    private readonly WaterBenchOptions _options=new(){Enabled=true,EnableSupervisedControl=true,
        MasterHardwareId="000000000001",SlaveHardwareId="000000000002"};
    private EvidenceSpool Open()=>new(_root,1048576,100);
    private static JsonElement Status(WaterBenchSession s)=>JsonSerializer.SerializeToElement(s.Snapshot());
    private void Identify(WaterBenchSession s, bool outputsEnabled = true)
    {
        foreach(bool master in new[]{true,false})
        {
            var ports=Enumerable.Range(0,master?19:13).Select(i=>new{
                portId=i==0?(master?"reserve-vial-drain":"reserve-dosing"):"port-"+i,
                discovery="declared",remoteControl=false,assigned=i!=0});
            s.Feed(master,"INVENTORY "+JsonSerializer.Serialize(new{schemaVersion=1,revision=2,
                role=master?"master":"slave",board=master?"EITEK-WERS3-8IO-4AI":"ESP32-S3-N16R8",
                hardwareId=master?_options.MasterHardwareId:_options.SlaveHardwareId,
                outputsEnabled,rs485Enabled=true,cameraSupported=true,ports}));
        }
    }
    private static void Fresh(WaterBenchSession s,int dirty=0,int state=0,string local="0")
    {
        s.Feed(true,"BATCH STATUS "+JsonSerializer.Serialize(new{batch_id="",state,mask=0,work=0,owner=0,
            started=0,reacting=0,imaged=0,drained=0}));
        s.Feed(true,"CLEAN STATUS "+JsonSerializer.Serialize(new{step="idle",dirty_mask=dirty,selected_mask=0,
            verified_mask=0,vial=0,cycle=0,storage_ok=true,ready_for_assay=dirty==0}));
        s.Feed(true,$"link=1 local={local} armed=0 slave_state=0 slave_ch=0 cal_mask=0x7f dirty_mask={dirty} storage_ok=1");
    }
    private static void Handshake(WaterBenchSession s,List<string> writes)
    {
        s.Maintain();var hello=writes.Last();Assert.StartsWith("gw hello ",hello);
        s.Feed(true,"GW HELLO "+JsonSerializer.Serialize(new{version=1,nonce=hello["gw hello ".Length..],
            boot_id="0123456789abcdef",last_seq=0,uptime_ms=100}));
    }
    [Fact]
    public async Task CameraChecksRequireDisabledOutputsAndAnIdleReadOnlySession()
    {
        _options.EnableSupervisedControl=false;
        _options.EnableCameraHealthSync=true;
        _options.EnableSensorDiagnosticSync=true;
        _options.WifiListenAddress="127.0.0.1";
        _options.BackendStationId=Guid.NewGuid();
        var master=new List<string>();
        var slave=new List<string>();
        var s=new WaterBenchSession(_options,Open());
        s.Connected(master.Add,slave.Add);
        Identify(s);
        Handshake(s,master);
        Fresh(s);
        Assert.Null(await s.CheckCameraAsync(default));
        Assert.Empty(slave);
        s.Disconnected(true);
        s.Connected(master.Add,slave.Add);
        Identify(s,false);
        Handshake(s,master);
        Fresh(s,local:"1");
        Assert.Null(await s.CheckCameraAsync(default));
        Fresh(s);
        _options.EnableBackendControl=true;
        Assert.Null(await s.CheckCameraAsync(default));
        _options.EnableBackendControl=false;
        Assert.Empty(slave);
        var pending=s.CheckCameraAsync(default);
        Assert.Null(await s.CheckCameraAsync(default));
        var command=Assert.Single(slave);
        Assert.StartsWith("capture ",command);
        s.Feed(false,"CAM ERROR "+command[8..]+" not_ready_or_busy");
        Assert.Equal("failed",(await pending)?.Result);
        var later=s.CheckCameraAsync(default);
        s.Disconnected(true);
        Assert.Null(await later);
        Assert.All(master, cmd=>Assert.StartsWith("gw hello ",cmd));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsOnlyImageHealthAndDoesNotUploadAnImage(bool correctCrc)
    {
        _options.EnableSupervisedControl=false;
        _options.EnableCameraHealthSync=true;
        _options.EnableSensorDiagnosticSync=true;
        _options.WifiListenAddress="127.0.0.1";
        _options.BackendStationId=Guid.NewGuid();
        var master=new List<string>();
        var slave=new List<string>();
        var s=new WaterBenchSession(_options,Open());
        s.Connected(master.Add,slave.Add);
        Identify(s,false);
        Handshake(s,master);
        Fresh(s);
        using var image=new SkiaSharp.SKBitmap(160,120);
        image.Erase(SkiaSharp.SKColors.Yellow);
        using var jpeg=image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg,90);
        var bytes=jpeg.ToArray();
        var check=s.CheckCameraAsync(default);
        var id=Assert.Single(slave)[8..];
        var crc=WireProtocol.Crc32(bytes) ^ (correctCrc ? 0u : 1u);
        s.Feed(false,$"CAM BEGIN {id} 1 160 120 {bytes.Length} {crc:x8}");
        for(int i=0;i<bytes.Length;i+=32)
            s.Feed(false,$"CAM DATA {id} {i} {Convert.ToHexString(bytes.AsSpan(i,Math.Min(32,bytes.Length-i)))}");
        s.Feed(false,$"CAM END {id}");
        var report=Assert.IsType<CameraHealthReport>(await check);
        Assert.Equal(correctCrc ? "verified" : "failed", report.Result);
        Assert.Equal(_options.BackendStationId,report.StationId);
        Assert.Equal(5,JsonSerializer.SerializeToElement(report).EnumerateObject().Count());
        Assert.False(Status(s).GetProperty("controlEnabled").GetBoolean());
        Assert.False(Status(s).GetProperty("remoteControlEnabled").GetBoolean());
        Assert.Empty(Status(s).GetProperty("savedCaptureIds").EnumerateArray());
        Assert.Null(WaterBenchCameraHealthWorker.Endpoint("http://example.invalid"));
        Assert.Equal("/api/edge/water-bench/camera-status",
            WaterBenchCameraHealthWorker.Endpoint("https://api.example.invalid")?.AbsolutePath);
    }

    [Fact]
    public void WifiHeartbeatFollowsLivePongsWithoutGatewayHandshake()
    {
        _options.EnableSupervisedControl=false;
        var session=new WaterBenchSession(_options,Open());
        session.Connected(_=>{},_=>{});
        Assert.Null(session.WifiHeartbeatPeers());
        session.ObserveWifiPong(true);
        Assert.Null(session.WifiHeartbeatPeers());
        session.ObserveWifiPong(false);
        var peers=JsonSerializer.SerializeToElement(session.WifiHeartbeatPeers());
        Assert.Equal(_options.MasterHardwareId,peers.GetProperty("masterHardwareId").GetString());
        Assert.Equal(_options.SlaveHardwareId,peers.GetProperty("slaveHardwareId").GetString());
        session.Disconnected();
        Assert.Null(session.WifiHeartbeatPeers());
    }
    [Fact]
    public void WifiRawDiagnosticsRequireIdentifiedSlaveAndExpireOnDisconnect()
    {
        _options.EnableSupervisedControl=false;
        _options.EnableSensorDiagnosticSync=true;
        _options.WifiListenAddress="127.0.0.1";
        _options.BackendStationId=Guid.NewGuid();
        var session=new WaterBenchSession(_options,Open());
        session.Connected(_=>{},_=>{});
        const string diagnostic="""
            SENSOR DIAG {"schema":1,"source":"slave_adc1","calibrated":false,"peer":"000000000002","boot":5,"sequence":7,"age_ms":0,"ph_pin_mv":1400,"tds_pin_mv":110,"rtd_raw":null,"rtd_fault":null,"ph":null,"tds_ppm":null,"temperature_c":null}
            """;
        session.Feed(false,diagnostic);
        Assert.Null(session.DiagnosticUpload());
        Identify(session);
        session.Feed(true,diagnostic);
        Assert.Null(session.DiagnosticUpload());
        session.Feed(false,diagnostic.Replace("000000000002","000000000099"));
        Assert.Null(session.DiagnosticUpload());
        session.Feed(false,diagnostic);
        var sample=Assert.IsType<SensorDiagnosticUpload>(session.DiagnosticUpload());
        Assert.Equal(_options.BackendStationId,sample.StationId);
        Assert.Equal(1400,sample.PhPinMv);
        Assert.Equal(110,sample.TdsPinMv);
        Assert.Null(sample.RtdRaw);
        Assert.False(sample.Calibrated);
        session.Disconnected();
        Assert.Null(session.DiagnosticUpload());
    }
    [Fact]
    public void EveryRestartRequiresFreshLocalInspectionAndNeverReplays()
    {
        var writes=new List<string>();var s=new WaterBenchSession(_options,Open());s.Connected(writes.Add);Identify(s);
        Assert.True(Status(s).GetProperty("recoveryRequired").GetBoolean());
        s.Maintain();Assert.Empty(writes);
        Assert.False(s.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        Assert.True(s.TryCommand(new(Guid.NewGuid(),"batchStatus"),out _));Assert.Equal("batch status",writes.Last());
        var confirm=new BenchRecoveryRequest(Guid.NewGuid(),true,"Inspected isolated bench");
        Assert.False(s.TryRecover(confirm,out _));Fresh(s);
        Assert.False(s.TryRecover(confirm with{InspectionConfirmed=false},out _));
        Assert.True(s.TryRecover(confirm,out _));Assert.Single(Directory.GetFiles(_root,"recovery-*.json"));
        Assert.False(Status(s).GetProperty("gatewayReady").GetBoolean());
        Assert.False(s.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        Handshake(s,writes);Assert.False(s.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        Fresh(s);Assert.True(s.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        Assert.StartsWith("gw ",writes.Last());
        var reopened=new WaterBenchSession(_options,Open());var later=new List<string>();reopened.Connected(later.Add);Identify(reopened);
        Assert.False(reopened.TryCommand(new(Guid.NewGuid(),"manual",Mask:7),out _));
        Assert.Empty(later);
        Fresh(reopened);Assert.False(reopened.TryRecover(confirm,out _)); // immutable recovery request ID
        Assert.True(Status(reopened).GetProperty("recoveryRequired").GetBoolean());
    }
    [Fact]
    public void DirtyBenchCanRecoverForSupervisedCleaningButCannotStartAssay()
    {
        var s=new WaterBenchSession(_options,Open());var writes=new List<string>();s.Connected(writes.Add);Identify(s);
        Fresh(s,dirty:7,local:"1");var request=new BenchRecoveryRequest(Guid.NewGuid(),true,"Inspected outputs and waste path");
        Assert.False(s.TryRecover(request,out _));
        Fresh(s,dirty:7);Assert.True(s.TryRecover(request,out _));Handshake(s,writes);Fresh(s,dirty:7);
        Assert.False(s.TryCommand(new(Guid.NewGuid(),"manual",Mask:1),out _));
        Assert.False(s.TryCommand(new(Guid.NewGuid(),"scheduled",Mask:7),out _));
    }
    [Fact]
    public void StopLocksRecoveryAndStillWritesWithFullEvidenceSpool()
    {
        var spool=Open();var s=new WaterBenchSession(_options,spool);var writes=new List<string>();s.Connected(writes.Add);
        Identify(s);Fresh(s);
        while(spool.HasCapacity)spool.Event(new{padding=new string('a',4096)});
        var request=new BenchCommand(Guid.NewGuid(),"stop");
        Assert.True(s.TryCommand(request,out _));Assert.Equal("stop",writes.Last());
        Assert.True(s.TryCommand(request,out _));Assert.Equal(2,writes.Count(x=>x=="stop"));
        Assert.True(Status(s).GetProperty("recoveryRequired").GetBoolean());
        Assert.False(s.TryRecover(new(Guid.NewGuid(),true,"Inspected"),out _));
    }
    [Fact]
    public void StopTransportFailureAndDisconnectRemainLocked()
    {
        var s=new WaterBenchSession(_options,Open());s.Connected(_=>throw new IOException("serial failed"));
        Assert.False(s.TryCommand(new(Guid.NewGuid(),"stop"),out var message));
        Assert.Contains("physical emergency stop",message);
        s.Disconnected();Assert.True(Status(s).GetProperty("recoveryRequired").GetBoolean());
    }
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
}
