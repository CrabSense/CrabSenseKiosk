using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed record BackendBenchCommand(Guid RequestId,Guid StationId,int ExpectedConfigurationVersion,
    Guid ExpectedConnectionId,string? ExpectedBootId,string? ExpectedBatchId,Guid? ExpectedPromptId,
    string Action,int Id,int Mask,uint CaptureId,Guid? SlotId,bool InspectionConfirmed,string Reason,
    DateTimeOffset CreatedAt,DateTimeOffset ExpiresAt,uint[]? Values=null)
{
    internal BenchCommand ToBenchCommand()=>new(RequestId,Action,Id,Mask,CaptureId,Values);
    internal bool Valid()
    {
        if(RequestId==Guid.Empty||StationId==Guid.Empty||ExpectedConnectionId==Guid.Empty||ExpectedConfigurationVersion<0||
            ExpectedPromptId==Guid.Empty||SlotId==Guid.Empty||
            ExpectedBootId is not null&&!WireProtocol.BatchId(ExpectedBootId)||
            ExpectedBatchId is not null&&!WireProtocol.BatchId(ExpectedBatchId)||
            string.IsNullOrWhiteSpace(Reason)||Reason.Length>200||Reason.Any(char.IsControl)||
            CreatedAt==default||ExpiresAt<=CreatedAt||ExpiresAt-CreatedAt>TimeSpan.FromMinutes(5))return false;
        if(Action is "recovery" or "scheduleApprove")
            return Id==0&&Mask==0&&CaptureId==0&&(Values is null||Values.Length==0)&&
                (Action=="recovery"?InspectionConfirmed&&SlotId is null:!InspectionConfirmed&&SlotId is {} slot&&slot!=Guid.Empty);
        if(SlotId is not null||InspectionConfirmed&&Action is not ("batchReset" or "cleanReset"))return false;
        if(Action=="stop")return Id==0&&Mask==0&&CaptureId==0&&(Values is null||Values.Length==0);
        if(WaterBenchSession.BuildCommand(ToBenchCommand(),allowLegacy:true) is null)return false;
        if(Action is "manual" or "scheduled" or "cleanStart")return Id==0&&CaptureId==0;
        if(Action is "route" or "confirm" or "optical" or "cleanRoute" or "cleanVerify")
            return Mask==0&&CaptureId==0&&ExpectedPromptId is {} prompt&&prompt!=Guid.Empty;
        if(Action=="image")return Mask==0&&ExpectedPromptId is {} imagePrompt&&imagePrompt!=Guid.Empty;
        if(Action is "assayProfile" or "cleanProfile")return Mask==0&&CaptureId==0;
        return (Action is "batchReset" or "cleanReset" or "batchStatus" or "cleanStatus")&&Id==0&&Mask==0&&CaptureId==0;
    }
}
internal sealed record BenchControlOutcome(Guid RequestId,string Status,string? Message=null);
internal sealed record BackendBenchControlReply(Guid StationId,int ConfigurationVersion,BackendBenchCommand[] Commands,
    Guid[] ReconcileRequestIds,DateTimeOffset ReceivedAt);
internal sealed record BackendBenchControlResponse(bool Success,BackendBenchControlReply? Data);
internal sealed record BenchControlReceipt(int Version,BackendBenchCommand Command,DateTimeOffset ReceivedAt);
internal sealed record BenchControlTerminal(int Version,Guid RequestId,string ReceiptSha256,BenchControlOutcome Outcome);

// A remote delivery is consumed durably before invoking existing session controls. A receipt without
// a result after restart is uncertain, never permission to replay. Physical command journals remain
// authoritative for firmware ACKs; this ledger also covers recovery, probes and STOP.
internal sealed class BenchControlJournal:IDisposable
{
    private readonly string _root;
    private readonly FileStream _lease;
    private readonly int _maxFiles;
    private readonly long _maxBytes;
    internal BenchControlJournal(string root,int maxFiles=20000,long maxBytes=32*1024*1024)
    {
        _root=Path.GetFullPath(root);Directory.CreateDirectory(_root);
        if((File.GetAttributes(_root)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked control journal.");
        _maxFiles=Math.Clamp(maxFiles,100,20000);_maxBytes=Math.Clamp(maxBytes,1024*1024,32*1024*1024);
        _lease=new FileStream(Path.Combine(_root,"writer.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
    private string ReceiptPath(Guid id)=>Path.Combine(_root,"receipt-"+id.ToString("N")+".json");
    private string OutcomePath(Guid id)=>Path.Combine(_root,"terminal-"+id.ToString("N")+".json");
    private void Put(string path,byte[] bytes)
    {
        if(bytes.Length>16384)throw new IOException("Control journal entry too large.");
        var files=Directory.EnumerateFiles(_root).Take(_maxFiles+1).Select(p=>new FileInfo(p)).ToArray();
        if(files.Length>=_maxFiles||files.Sum(f=>f.Length)+bytes.Length+16384>_maxBytes)
            throw new IOException("Control journal capacity reached.");
        var temporary=Path.Combine(_root,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {file.Write(bytes);file.Flush(flushToDisk:true);}
            File.Move(temporary,path,overwrite:false);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    internal bool Contains(Guid id)=>File.Exists(ReceiptPath(id));
    internal void Begin(BackendBenchCommand command)
    {
        if(!command.Valid())throw new FormatException("Invalid backend command.");
        Put(ReceiptPath(command.RequestId),JsonSerializer.SerializeToUtf8Bytes(new BenchControlReceipt(1,command,DateTimeOffset.UtcNow),BenchMediaManifest.Json));
    }
    internal BackendBenchCommand Read(Guid id)
    {
        var receipt=BenchCommandAudit.Object(BenchCommandAudit.Read(ReceiptPath(id),16384))
            .Deserialize<BenchControlReceipt>(BenchMediaManifest.Json)??throw new FormatException("Missing control receipt.");
        if(receipt.Version!=1||receipt.Command is null||receipt.Command.RequestId!=id||!receipt.Command.Valid())throw new FormatException("Control receipt identity.");
        return receipt.Command;
    }
    internal void Finish(BenchControlOutcome outcome)
    {
        if(outcome.Status=="awaiting_ack")return;
        _=Read(outcome.RequestId);
        string hash=BenchCommandAudit.Digest(BenchCommandAudit.Read(ReceiptPath(outcome.RequestId),16384));
        Put(OutcomePath(outcome.RequestId),JsonSerializer.SerializeToUtf8Bytes(new BenchControlTerminal(1,outcome.RequestId,hash,outcome),BenchMediaManifest.Json));
    }
    internal BenchControlOutcome? Terminal(Guid id)
    {
        if(!File.Exists(OutcomePath(id)))return null;
        var entry=BenchCommandAudit.Object(BenchCommandAudit.Read(OutcomePath(id),16384))
            .Deserialize<BenchControlTerminal>(BenchMediaManifest.Json)??throw new FormatException("Missing control outcome.");
        if(entry.Version!=1||entry.RequestId!=id||entry.Outcome is null||entry.Outcome.RequestId!=id||
            entry.ReceiptSha256!=BenchCommandAudit.Digest(BenchCommandAudit.Read(ReceiptPath(id),16384))||
            entry.Outcome.Status is not ("acknowledged" or "accepted" or "rejected" or "unknown_no_replay"))
            throw new FormatException("Control outcome binding.");
        return entry.Outcome;
    }
    public void Dispose()=>_lease.Dispose();
}

internal sealed class BackendBenchControlRunner(WaterBenchSession session,BenchSchedule schedule,BenchControlJournal journal)
{
    internal static string CleanMessage(string message)=>new(message.Where(c=>!char.IsControl(c)).Take(500).ToArray());
    internal BenchControlOutcome Reconcile(Guid id)
    {
        try
        {
            if(!journal.Contains(id))return new(id,"unknown_no_replay","No local dispatch receipt. The command will not be replayed.");
            var command=journal.Read(id);
            if(journal.Terminal(id) is {} terminal)return terminal;
            var physicalId=command.Action=="scheduleApprove"?command.SlotId!.Value:id;
            var status=session.CommandStatus(physicalId);
            if(status is not null)
            {
                var value=JsonSerializer.SerializeToElement(status,BenchMediaManifest.Json);
                if(value.TryGetProperty("attempt",out var attempt)&&attempt.ValueKind==JsonValueKind.Object)
                {
                    var expected=command.Action=="scheduleApprove"?new BenchCommand(physicalId,"scheduled",Mask:7):command.ToBenchCommand();
                    var actual=attempt.GetProperty("request").Deserialize<BenchCommand>(BenchMediaManifest.Json);
                    if(actual is null||attempt.GetProperty("stationId").GetGuid()!=command.StationId||
                        attempt.GetProperty("connectionId").GetGuid()!=command.ExpectedConnectionId||
                        attempt.GetProperty("bootId").GetString()!=command.ExpectedBootId||
                        !JsonSerializer.SerializeToUtf8Bytes(actual,BenchMediaManifest.Json)
                            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected,BenchMediaManifest.Json)))
                        return new(id,"unknown_no_replay","Command evidence does not match the received request. No replay.");
                }
                var state=value.GetProperty("state").GetString();
                string mapped=state switch {"accepted"=>"acknowledged","rejected"=>"rejected","awaiting_ack"=>"awaiting_ack",_=>"unknown_no_replay"};
                var reason=value.TryGetProperty("reason",out var r)&&r.ValueKind==JsonValueKind.String?r.GetString():null;
                var outcome=new BenchControlOutcome(id,mapped,reason is null?null:CleanMessage(reason));
                if(mapped!="awaiting_ack")journal.Finish(outcome);
                return outcome;
            }
            return new(id,"unknown_no_replay","Delivery was consumed without a verified outcome. Inspect current state; no replay.");
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {return new(id,"unknown_no_replay","Local command evidence is unavailable or invalid. No replay.");}
    }
    internal BenchControlOutcome Dispatch(BackendBenchCommand request,int configurationVersion)
    {
        if(!request.Valid())return new(request.RequestId,"rejected","Invalid typed command envelope.");
        bool receiptSaved=false,previousReceipt=false;
        try
        {
            if(journal.Contains(request.RequestId))
            {
                previousReceipt=true;
                var original=journal.Read(request.RequestId);
                if(!JsonSerializer.SerializeToUtf8Bytes(original,BenchMediaManifest.Json)
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(request,BenchMediaManifest.Json)))
                    return new(request.RequestId,"unknown_no_replay","Request ID was reused with different data. No replay.");
                return Reconcile(request.RequestId);
            }
            journal.Begin(request);receiptSaved=true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
        {
            if(previousReceipt)return new(request.RequestId,"unknown_no_replay","Existing delivery evidence is invalid. No replay.");
            // STOP retains the existing best-effort behavior even when disk persistence fails.
            if(request.Action!="stop")return new(request.RequestId,"rejected","Could not persist delivery; nothing was dispatched.");
        }
        bool accepted;string message;
        if(request.Action=="scheduleApprove")accepted=schedule.ApproveBackend(request,DateTimeOffset.UtcNow,out message);
        else accepted=schedule.DispatchBackend(request,out message);
        var actualId=request.Action=="scheduleApprove"?request.SlotId!.Value:request.RequestId;
        if(receiptSaved&&session.CommandStatus(actualId) is not null)return Reconcile(request.RequestId);
        var outcome=new BenchControlOutcome(request.RequestId,accepted?"accepted":"rejected",CleanMessage(message));
        if(receiptSaved)
        {
            try{journal.Finish(outcome);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
            {return new(request.RequestId,"unknown_no_replay","Dispatch result could not be saved; inspect state. No replay.");}
        }
        return outcome;
    }
}

public sealed class BackendBenchControlWorker(IHttpClientFactory clients,IOptions<EdgeGatewayOptions> gateway,
    IOptions<WaterBenchOptions> options,WaterBenchSession session,BenchSchedule schedule,
    ILogger<BackendBenchControlWorker> log):BackgroundService
{
    internal const string HttpName="water-bench-control";
    internal static Uri? Endpoint(string? root)
    {
        if(!Uri.TryCreate(root,UriKind.Absolute,out var uri)||uri.Scheme!="https"||
            string.IsNullOrEmpty(uri.Host)||!string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Query)||
            !string.IsNullOrEmpty(uri.Fragment)||uri.AbsolutePath is not ("/" or "/api" or "/api/"))return null;
        return new Uri(uri,"/api/edge/water-bench/control-sync");
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var settings=options.Value;
        if(!settings.Enabled||!settings.EnableBackendControl||!settings.EnableSupervisedControl||!settings.UseBackendSchedule)return;
        var endpoint=Endpoint(gateway.Value.BackendUrl);
        if(endpoint is null||settings.BackendStationId==Guid.Empty)return;
        BenchControlJournal journal;
        try{journal=new(session.ControlDirectory,settings.MaxSpoolFiles,settings.MaxSpoolBytes);}
        catch(Exception ex)
        {log.LogWarning("WaterBench web control journal unavailable: {Type}",ex.GetType().Name);return;}
        using(journal)
        {
            var runner=new BackendBenchControlRunner(session,schedule,journal);
            var pending=new Dictionary<Guid,BenchControlOutcome>();
            while(!ct.IsCancellationRequested)
            {
                try
                {
                    var key=gateway.Value.KioskSecret;
                    if(endpoint!=Endpoint(gateway.Value.BackendUrl)||string.IsNullOrWhiteSpace(key)||key.Length>4096||key.Any(char.IsControl))
                        throw new InvalidOperationException("Backend control provisioning unavailable.");
                    session.ProbeBackendStatus();
                    foreach(var id in pending.Where(x=>x.Value.Status=="awaiting_ack").Select(x=>x.Key).ToArray())
                        pending[id]=runner.Reconcile(id);
                    var status=JsonSerializer.SerializeToElement(session.Snapshot(),BenchMediaManifest.Json);
                    var version=schedule.BackendConfigurationVersion;
                    var reports=pending.Values.Take(100).ToArray();
                    using var client=clients.CreateClient(HttpName);
                    using var request=new HttpRequestMessage(HttpMethod.Post,endpoint){Content=JsonContent.Create(new {
                        stationId=settings.BackendStationId,configurationVersion=version,
                        connectionId=status.GetProperty("connection").GetGuid(),bootId=status.GetProperty("gatewayBootId").GetString(),
                        observedAt=DateTimeOffset.UtcNow,status,schedule=schedule.Snapshot(DateTimeOffset.UtcNow),outcomes=reports
                    },options:BenchMediaManifest.Json)};
                    request.Headers.Add("X-Kiosk-Key",key.Trim());
                    using var response=await client.SendAsync(request,ct);
                    if(response.StatusCode!=HttpStatusCode.OK||response.Content.Headers.ContentType?.MediaType!="application/json")
                        throw new HttpRequestException("Backend rejected control sync.");
                    var bytes=await response.Content.ReadAsByteArrayAsync(ct);
                    if(bytes.Length is <2 or >65536)throw new FormatException("Control reply size.");
                    var reply=JsonSerializer.Deserialize<BackendBenchControlResponse>(bytes,BenchMediaManifest.Json);
                    var data=reply?.Data;
                    if(reply?.Success!=true||data is null||data.StationId!=settings.BackendStationId||data.ConfigurationVersion!=version||
                        data.Commands is null||data.Commands.Length>1||data.ReconcileRequestIds is null||data.ReconcileRequestIds.Length>100||
                        data.ReconcileRequestIds.Any(x=>x==Guid.Empty)||data.ReconcileRequestIds.Distinct().Count()!=data.ReconcileRequestIds.Length)
                        throw new FormatException("Control reply scope.");
                    foreach(var sent in reports.Where(x=>x.Status!="awaiting_ack"))pending.Remove(sent.RequestId);
                    foreach(var id in data.ReconcileRequestIds)pending[id]=runner.Reconcile(id);
                    foreach(var command in data.Commands)
                    {
                        if(command is null||command.StationId!=settings.BackendStationId||command.ExpectedConfigurationVersion!=version)
                            throw new FormatException("Claimed command scope.");
                        pending[command.RequestId]=runner.Dispatch(command,version);
                    }
                }
                catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
                catch(Exception ex)
                {log.LogWarning("WaterBench web control sync skipped: {Type}",ex.GetType().Name);}
                try{await Task.Delay(TimeSpan.FromSeconds(2),ct);}
                catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
            }
        }
    }
}
