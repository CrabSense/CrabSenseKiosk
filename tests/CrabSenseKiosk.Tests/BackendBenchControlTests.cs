using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using SkiaSharp;
using Xunit;

namespace CrabSenseKiosk.Tests;

public sealed class BackendBenchControlTests:IDisposable
{
    private const string Boot="0123456789abcdef",Batch="abcdef0123456789";
    private readonly string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
    private readonly WaterBenchOptions options=new(){Enabled=true,EnableSupervisedControl=true,EnableBackendControl=true,
        UseBackendSchedule=true,BackendStationId=Guid.NewGuid(),MasterHardwareId="000000000001",SlaveHardwareId="000000000002"};
    private readonly List<string> writes=new();
    private readonly WaterBenchSession session;
    private readonly BenchSchedule schedule;
    private BenchControlJournal journal;
    private BackendBenchControlRunner runner;
    public BackendBenchControlTests()
    {
        session=new(options,new EvidenceSpool(root,8*1024*1024,1000));
        schedule=new(options,session,Path.Combine(root,"schedule"),DateTimeOffset.UtcNow);
        Assert.True(schedule.ApplyBackend(Configuration(1),DateTimeOffset.UtcNow));
        journal=new(session.ControlDirectory);runner=new(session,schedule,journal);
        session.Connected(writes.Add);Identify();Fresh();
        Assert.True(session.TryRecover(new(Guid.NewGuid(),true,"Observed the idle test controller"),out _));
        session.Maintain();string hello=writes.Last();
        session.Feed(true,"GW HELLO "+JsonSerializer.Serialize(new{version=1,nonce=hello["gw hello ".Length..],
            boot_id=Boot,last_seq=0,uptime_ms=100}));
        Fresh();
    }
    private BackendBenchConfiguration Configuration(int version)=>new(options.BackendStationId,options.MasterHardwareId,
        options.SlaveHardwareId,version,true,true,true,new[]{"00:00"},5,
        new[]{new BackendBenchTarget("NO2",Guid.Parse("00000000-0000-0000-0000-000000000001")),
            new BackendBenchTarget("NO3",Guid.Parse("00000000-0000-0000-0000-000000000002")),
            new BackendBenchTarget("NH3",Guid.Parse("00000000-0000-0000-0000-000000000003"))},
        "RAS_RETURN","UTC+07:00","kiosk_supervised",false);
    private JsonElement Snapshot()=>JsonSerializer.SerializeToElement(session.Snapshot(),BenchMediaManifest.Json);
    [Fact]
    public void TwinIsPairedReadOnlyAndCannotRefreshTheControlSnapshot()
    {
        var before=Snapshot();
        var written=writes.Count;
        session.Feed(true,"TWIN 1 0 1 2");
        Assert.Null(session.ReadTwin(1));
        session.Feed(false,"TWIN 1 4 1 0");
        var payload=JsonSerializer.SerializeToElement(session.ReadTwin(1),BenchMediaManifest.Json);
        Assert.Equal(options.BackendStationId,payload.GetProperty("stationId").GetGuid());
        Assert.Equal(Boot,payload.GetProperty("bootId").GetString());
        Assert.Equal(before.GetProperty("connection").GetGuid(),payload.GetProperty("connectionId").GetGuid());
        Assert.Equal(4,payload.GetProperty("reading").GetProperty("dosing").GetInt32());
        Assert.Equal(2,payload.GetProperty("reading").GetProperty("vial").GetInt32());
        session.Feed(false,"TWIN 1 0 1 0");
        session.Feed(true,"TWIN invalid");
        Assert.Null(session.ReadTwin(1));
        Assert.Equal(before.GetProperty("telemetryReceivedAt").GetString(),Snapshot().GetProperty("telemetryReceivedAt").GetString());
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
        Assert.Equal(written,writes.Count);
        session.Disconnected();
        Assert.Null(session.ReadTwin(1));
    }
    [Fact]
    public async Task LocalTwinOnlyEmitsIdentifiedSignalsAndCannotReceiveCommands()
    {
        Assert.Null(session.ReadLocalTwin());
        options.EnableLocalTwin = true;
        options.EnableBackendControl = false;
        var sent = writes.Count;
        Assert.Equal("signals", session.ReadLocalTwin()!.State);
        session.Feed(true,"TWIN 1 0 1 1");
        Assert.Null(session.ReadLocalTwin()!.Reading);
        session.Feed(false,"TWIN 1 2 1 0");
        var worker = new LocalBenchTwinWorker(session,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalBenchTwinWorker>.Instance);
        var name = Guid.NewGuid().ToString("N");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serving = worker.ServeAsync(name, cancel.Token);
        await using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name,
            System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cancel.Token);
        using var reader = new StreamReader(pipe);
        using var packet = JsonDocument.Parse((await reader.ReadLineAsync(cancel.Token))!);
        var sample = packet.RootElement;
        Assert.Equal("live", sample.GetProperty("state").GetString());
        Assert.False(sample.GetProperty("physicalFlowMeasured").GetBoolean());
        Assert.Equal(2, sample.GetProperty("reading").GetProperty("dosing").GetInt32());
        await pipe.WriteAsync("untrusted text\n"u8.ToArray(), cancel.Token);
        session.Disconnected();
        Assert.Equal("boards", session.ReadLocalTwin()!.State);
        Assert.Null(session.ReadLocalTwin()!.Reading);
        await cancel.CancelAsync();
        try { await serving; } catch (OperationCanceledException) { }
        Assert.Equal(sent, writes.Count);
    }

    private void Identify()
    {
        foreach(bool master in new[]{true,false})
        {
            var ports=Enumerable.Range(0,master?19:13).Select(i=>new{portId=i==0?(master?"reserve-vial-drain":"reserve-dosing"):"port-"+i,
                discovery="declared",remoteControl=false,assigned=i!=0});
            session.Feed(master,"INVENTORY "+JsonSerializer.Serialize(new{schemaVersion=1,revision=2,role=master?"master":"slave",
                board=master?"EITEK-WERS3-8IO-4AI":"ESP32-S3-N16R8",hardwareId=master?options.MasterHardwareId:options.SlaveHardwareId,
                outputsEnabled=true,rs485Enabled=true,cameraSupported=true,ports}));
        }
    }
    private void Fresh(int state=0,int dirty=0,string local="0")
    {
        session.Feed(true,"BATCH STATUS "+JsonSerializer.Serialize(new{batch_id=state==0?"":Batch,state,mask=state==0?0:1,
            work=0,owner=0,started=0,reacting=0,imaged=0,drained=0,no2="idle",no3="idle",nh3="idle"}));
        session.Feed(true,"CLEAN STATUS "+JsonSerializer.Serialize(new{step="idle",dirty_mask=dirty,selected_mask=0,
            verified_mask=0,vial=0,cycle=0,storage_ok=true,ready_for_assay=dirty==0}));
        session.Feed(true,$"link=1 local={local} armed=0 slave_state=0 slave_ch=0 cal_mask=0x7f dirty_mask={dirty} storage_ok=1");
    }
    private BackendBenchCommand Request(string action,int id=0,int mask=0,uint[]? values=null,bool inspected=false)
    {
        var s=Snapshot();var prompt=s.GetProperty("operatorPrompt");var now=DateTimeOffset.UtcNow;
        return new(Guid.NewGuid(),options.BackendStationId,schedule.BackendConfigurationVersion,
            s.GetProperty("connection").GetGuid(),s.GetProperty("gatewayBootId").GetString(),s.GetProperty("activeBatch").GetString(),
            WaterBenchSession.IsPromptAction(action)&&prompt.ValueKind==JsonValueKind.Object?prompt.GetProperty("promptId").GetGuid():null,
            action,id,mask,0,null,inspected,"Operator confirmed the observed test step",now,now.AddSeconds(60),values);
    }
    private void Ack(Guid id,uint seq,bool accepted=true,string batch="")=>session.Feed(true,"GW ACK "+JsonSerializer.Serialize(new {
        version=1,boot_id=Boot,request_id=id.ToString("N"),seq,accepted,reason=accepted?"accepted":"rejected",uptime_ms=101,batch_id=batch}));
    private void StartBatch(int mask=1)
    {
        var start=new BenchCommand(Guid.NewGuid(),"manual",Mask:mask);Assert.True(session.TryCommand(start,out _));
        session.Feed(true,$"BATCH START {Batch} mode=manual mask={mask}");Ack(start.RequestId,1,batch:Batch);
    }
    private void RouteStatus(object? pending,string batch=Batch,int mask=1)=>session.Feed(true,"BATCH STATUS "+
        JsonSerializer.Serialize(new{batch_id=batch,state=1,mask,work=0,owner=0,started=0,reacting=0,imaged=0,drained=0,
            route_pending=pending,no2="idle",no3="idle",nh3="idle"}));
    [Fact]
    public void ReceiptAndFirmwareAckPreventDuplicateDispatchAcrossJournalReopen()
    {
        var command=Request("assayProfile",1,values:new uint[]{100,100,10,10,100,100});
        int before=writes.Count;
        Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);
        Assert.Equal(before+1,writes.Count);
        Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);
        Assert.Equal(before+1,writes.Count);
        Ack(command.RequestId,1);
        Assert.Equal("acknowledged",runner.Reconcile(command.RequestId).Status);
        journal.Dispose();journal=new(session.ControlDirectory);runner=new(session,schedule,journal);
        Assert.Equal("acknowledged",runner.Dispatch(command,1).Status);
        Assert.Equal("unknown_no_replay",runner.Dispatch(command with{Reason="Different request body"},1).Status);
        Assert.Equal(before+1,writes.Count);
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Fact]
    public void ConsumedReceiptWithoutDispatchOrOutcomeIsNeverReplayed()
    {
        var command=Request("manual",mask:1);journal.Begin(command);int before=writes.Count;
        journal.Dispose();journal=new(session.ControlDirectory);runner=new(session,schedule,journal);
        Assert.Equal("unknown_no_replay",runner.Dispatch(command,1).Status);
        Assert.Equal(before,writes.Count);
        Assert.Equal("unknown_no_replay",runner.Reconcile(Guid.NewGuid()).Status);
        File.WriteAllText(Path.Combine(session.ControlDirectory,"receipt-"+command.RequestId.ToString("N")+".json"),
            "{\"version\":1,\"command\":null,\"receivedAt\":\"2026-12-07T00:00:00Z\"}");
        Assert.Equal("unknown_no_replay",runner.Reconcile(command.RequestId).Status);
        Assert.Equal("unknown_no_replay",runner.Dispatch(command,1).Status);
        Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void PromptBindingPreventsAnOldConfirmationAdvancingTheNextStep()
    {
        StartBatch();session.Feed(true,$"BATCH STEP {Batch} 1 confirm_sample; manual confirmation: batch confirm 1");
        var first=Request("confirm",1);int before=writes.Count;
        Assert.Equal("awaiting_ack",runner.Dispatch(first,1).Status);
        session.Feed(true,$"BATCH STEP {Batch} 1 mix1; manual confirmation: batch confirm 1");Ack(first.RequestId,2,batch:Batch);
        var current=Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid();
        Assert.NotEqual(first.ExpectedPromptId,current);
        Assert.Equal("rejected",runner.Dispatch(first with{RequestId=Guid.NewGuid()},1).Status);
        Assert.Equal("rejected",runner.Dispatch(Request("confirm",2),1).Status);
        Assert.Equal(before+1,writes.Count);
        Assert.Equal("acknowledged",runner.Dispatch(first,1).Status);
    }
    [Fact]
    public void CanceledRouteCannotDispatchAndReopenedRouteGetsANewPromptIdentity()
    {
        StartBatch();session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");
        var old=Request("route",1);int before=writes.Count;
        RouteStatus(0);
        Assert.Equal(JsonValueKind.Null,Snapshot().GetProperty("operatorPrompt").ValueKind);
        Assert.Equal("rejected",runner.Dispatch(old,1).Status);Assert.Equal(before,writes.Count);
        session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");
        var current=Request("route",1);Assert.NotEqual(old.ExpectedPromptId,current.ExpectedPromptId);
        Assert.Equal("rejected",runner.Dispatch(old with{RequestId=Guid.NewGuid()},1).Status);
        Assert.Equal(before,writes.Count);Assert.Equal("awaiting_ack",runner.Dispatch(current,1).Status);
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectedRouteAckCannotResurrectAnObservedCancellation(bool statusFirst)
    {
        StartBatch();session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");
        var command=Request("route",1);Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);
        int before=writes.Count;
        if(statusFirst)RouteStatus(0);
        Ack(command.RequestId,2,accepted:false,batch:Batch);
        if(!statusFirst)
        {
            Assert.Equal(command.ExpectedPromptId,Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid());
            RouteStatus(0);
        }
        Assert.Equal("rejected",runner.Reconcile(command.RequestId).Status);
        Assert.Equal(JsonValueKind.Null,Snapshot().GetProperty("operatorPrompt").ValueKind);
        Assert.Equal("rejected",runner.Dispatch(command with{RequestId=Guid.NewGuid()},1).Status);
        Assert.Equal(before,writes.Count);Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Fact]
    public void LegacyStatusWithoutRouteFieldKeepsPromptAndRejectedAckRestoration()
    {
        StartBatch();session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");
        var command=Request("route",1);Fresh(state:1);
        Assert.Equal(command.ExpectedPromptId,Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid());
        Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);Fresh(state:1);
        Ack(command.RequestId,2,accepted:false,batch:Batch);
        Assert.Equal(command.ExpectedPromptId,Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid());
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void MatchingRouteStatusKeepsPromptButAnotherChannelRevokesIt(int channel)
    {
        StartBatch(7);session.Feed(true,$"BATCH ROUTE {Batch} {channel}; isolate feed");
        var command=Request("route",channel);RouteStatus(channel,mask:7);
        Assert.Equal(command.ExpectedPromptId,Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid());
        RouteStatus(channel==3?1:channel+1,mask:7);
        Assert.Equal(JsonValueKind.Null,Snapshot().GetProperty("operatorPrompt").ValueKind);
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Theory]
    [InlineData("STEP", " confirm_sample")]
    [InlineData("OPTICAL", "")]
    public void RouteCancellationDoesNotClearAnotherOperatorAction(string kind,string suffix)
    {
        StartBatch();session.Feed(true,$"BATCH {kind} {Batch} 1{suffix}; operator confirmation");
        var before=Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid();
        RouteStatus(0);
        Assert.Equal(before,Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid());
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Fact]
    public void RejectedRouteAckAfterRecipeStepDoesNotRestorePriorRoute()
    {
        StartBatch();session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");
        var command=Request("route",1);Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);
        session.Feed(true,$"BATCH STEP {Batch} 1 source");Ack(command.RequestId,2,accepted:false,batch:Batch);
        Assert.Equal(JsonValueKind.Null,Snapshot().GetProperty("operatorPrompt").ValueKind);
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
    }
    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(1.5)]
    [InlineData("1")]
    [InlineData(true)]
    [InlineData(null)]
    public void MalformedRouteStatusFailsClosed(object? pending)
    {
        StartBatch();session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");RouteStatus(pending);
        Assert.True(Snapshot().GetProperty("recoveryRequired").GetBoolean());
        Assert.Equal(JsonValueKind.Null,Snapshot().GetProperty("operatorPrompt").ValueKind);
    }
    [Fact]
    public void RouteStatusCannotUseAnotherBatchToAuthorizeAConfirmation()
    {
        StartBatch();session.Feed(true,$"BATCH ROUTE {Batch} 1; isolate feed");
        var command=Request("route",1);int before=writes.Count;
        RouteStatus(1,batch:"1111111111111111");
        Assert.True(Snapshot().GetProperty("recoveryRequired").GetBoolean());
        Assert.Equal(JsonValueKind.Null,Snapshot().GetProperty("operatorPrompt").ValueKind);
        Assert.Equal("rejected",runner.Dispatch(command,1).Status);Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void PowderMixPromptIsStableAndCannotBeConfirmedEarly()
    {
        StartBatch();session.Feed(true,$"BATCH STEP {Batch} 2 powder_mix; manual confirmation: batch confirm 2");
        var prompt=Snapshot().GetProperty("operatorPrompt");var id=prompt.GetProperty("promptId").GetGuid();
        session.Feed(true,$"BATCH STEP {Batch} 2 powder_mix; manual confirmation: batch confirm 2");
        Assert.Equal(id,Snapshot().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid());
        Assert.True(prompt.GetProperty("notBefore").GetDateTimeOffset()>DateTimeOffset.UtcNow);
        int before=writes.Count;Assert.Equal("rejected",runner.Dispatch(Request("confirm",2),1).Status);Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void ReactionTimingExposesTheObservedDeadlineWithoutSendingCommands()
    {
        StartBatch();session.Feed(true,"BATCH SESSION "+JsonSerializer.Serialize(new{batch_id=Batch,analyte="NO2",session_id=Batch+"-1"}));
        int before=writes.Count;
        session.Feed(true,$"BATCH REACTION {Batch} 1 start=110 duration=300000");
        var timing=Assert.Single(Snapshot().GetProperty("reactions").EnumerateArray());
        Assert.Equal("NO2",timing.GetProperty("analyte").GetString());
        Assert.Equal(300,timing.GetProperty("durationSeconds").GetInt32());
        Assert.Equal(TimeSpan.FromMinutes(5),timing.GetProperty("dueAt").GetDateTimeOffset()-timing.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void ImageConfirmationIsBoundToTheSavedJpegCaptureAndAnalyte()
    {
        StartBatch();session.Feed(true,"BATCH SESSION "+JsonSerializer.Serialize(new{batch_id=Batch,analyte="NO2",session_id=Batch+"-1"}));
        session.Feed(true,"BATCH IMAGE "+JsonSerializer.Serialize(new{batch_id=Batch,analyte="NO2",session_id=Batch+"-1",capture_id=5}));
        using var bitmap=new SKBitmap(16,16);bitmap.Erase(SKColors.Yellow);
        using var encoded=bitmap.Encode(SKEncodedImageFormat.Jpeg,90);var bytes=encoded.ToArray();
        session.Feed(false,$"CAM BEGIN 5 1 16 16 {bytes.Length} {WireProtocol.Crc32(bytes):x8}");
        for(int i=0;i<bytes.Length;i+=32)session.Feed(false,$"CAM DATA 5 {i} {Convert.ToHexString(bytes.AsSpan(i,Math.Min(32,bytes.Length-i)))}");
        session.Feed(false,"CAM END 5");
        var saved=Assert.Single(Snapshot().GetProperty("savedCaptures").EnumerateArray());
        Assert.Equal("NO2",saved.GetProperty("analyte").GetString());Assert.Equal(Batch+"-1",saved.GetProperty("sessionId").GetString());
        var command=Request("image",1) with{CaptureId=5};int before=writes.Count;
        Assert.Equal("rejected",runner.Dispatch(command with{RequestId=Guid.NewGuid(),CaptureId=6},1).Status);
        Assert.Equal(before,writes.Count);Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);
    }
    [Fact]
    public void ChangedConfigurationConnectionAndExpiredCommandCannotDispatch()
    {
        var request=Request("manual",mask:1);int before=writes.Count;
        Assert.Equal("rejected",runner.Dispatch(request with{ExpectedConnectionId=Guid.NewGuid()},1).Status);
        var now=DateTimeOffset.UtcNow;
        Assert.Equal("rejected",runner.Dispatch(request with{RequestId=Guid.NewGuid(),CreatedAt=now.AddSeconds(-30),ExpiresAt=now.AddSeconds(-1)},1).Status);
        Assert.True(schedule.ApplyBackend(Configuration(2),DateTimeOffset.UtcNow));
        Assert.Equal("rejected",runner.Dispatch(request with{RequestId=Guid.NewGuid()},1).Status);
        Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void ExplicitInspectedResetAfterStopKeepsRecoveryLockedUntilFreshIdleConfirmation()
    {
        StartBatch();Assert.True(session.TryCommand(new(Guid.NewGuid(),"stop"),out _));Fresh(state:3,dirty:1);
        Assert.Equal("operator_inspection_required",Snapshot().GetProperty("recoveryResetReadiness").GetProperty("batchReset").GetString());
        int before=writes.Count;
        Assert.Equal("rejected",runner.Dispatch(Request("batchReset"),1).Status);Assert.Equal(before,writes.Count);
        var reset=Request("batchReset",inspected:true);
        Assert.Equal("awaiting_ack",runner.Dispatch(reset,1).Status);
        Assert.True(Snapshot().GetProperty("recoveryRequired").GetBoolean());
        session.Feed(true,"BATCH RESET; operator confirms physical recovery and cleaning");Ack(reset.RequestId,2);
        Assert.Equal("acknowledged",runner.Reconcile(reset.RequestId).Status);
        Fresh(dirty:1);
        var recover=Request("recovery",inspected:true);
        Assert.Equal("accepted",runner.Dispatch(recover,1).Status);
        Assert.False(Snapshot().GetProperty("recoveryRequired").GetBoolean());
        Assert.False(Snapshot().GetProperty("gatewayReady").GetBoolean());
        Assert.Equal("rejected",runner.Dispatch(Request("manual",mask:1),1).Status);
    }
    [Fact]
    public void InspectionDoesNotOverrideActiveOutputsOrUncertainSequence()
    {
        StartBatch();Assert.True(session.TryCommand(new(Guid.NewGuid(),"stop"),out _));Fresh(state:3,dirty:1,local:"1");
        int before=writes.Count;
        Assert.Equal("rejected",runner.Dispatch(Request("batchReset",inspected:true),1).Status);
        Assert.Equal("controller_not_idle",Snapshot().GetProperty("recoveryResetReadiness").GetProperty("batchReset").GetString());
        Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void UnknownAckSequenceCannotBeResetFromWeb()
    {
        var command=Request("assayProfile",1,values:new uint[]{100,100,10,10,100,100});
        Assert.Equal("awaiting_ack",runner.Dispatch(command,1).Status);
        Assert.True(session.TryCommand(new(Guid.NewGuid(),"stop"),out _));Fresh(state:3,dirty:1);
        Assert.True(Snapshot().GetProperty("gatewaySequenceUncertain").GetBoolean());
        int before=writes.Count;
        Assert.Equal("rejected",runner.Dispatch(Request("batchReset",inspected:true),1).Status);
        Assert.Equal("unknown_no_replay",runner.Reconcile(command.RequestId).Status);
        Assert.Equal(before,writes.Count);
    }
    [Fact]
    public void OptInHttpsAndTypedProfileBoundariesAreRequired()
    {
        Assert.Null(BackendBenchControlWorker.Endpoint("http://localhost:8080"));
        Assert.Null(BackendBenchControlWorker.Endpoint("https://example.test/path"));
        Assert.Null(BackendBenchControlWorker.Endpoint("https://user:secret@example.test"));
        Assert.Equal("/api/edge/water-bench/control-sync",BackendBenchControlWorker.Endpoint("https://example.test/api")!.AbsolutePath);
        Assert.False(Request("raw\nstop").Valid());
        Assert.False(Request("assayProfile",2,values:new uint[]{100,100,10,10,100,100}).Valid());
        Assert.False(Request("cleanProfile",1,values:new uint[]{100,100,60001,100,100,1}).Valid());
        Assert.True(Request("cleanProfile",1,values:new uint[]{100,100,0,100,100,1}).Valid());
        options.EnableBackendControl=false;int before=writes.Count;
        Assert.Equal("rejected",runner.Dispatch(Request("manual",mask:1),1).Status);Assert.Equal(before,writes.Count);
    }
    public void Dispose(){journal.Dispose();schedule.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
}
