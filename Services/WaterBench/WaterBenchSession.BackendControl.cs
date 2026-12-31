using System.Text.Json;

namespace CrabSenseKiosk.Services.WaterBench;

public sealed record BenchOperatorPrompt(Guid PromptId,string Action,int Channel,string Analyte,string? BatchId,
    uint? CaptureId,string Step,string Message,DateTimeOffset ObservedAt,DateTimeOffset? NotBefore=null);
public sealed record BenchReactionTiming(string Analyte,DateTimeOffset StartedAt,int DurationSeconds,DateTimeOffset DueAt);

public sealed partial class WaterBenchSession
{
    private BenchOperatorPrompt? _operatorPrompt;
    private int? _observedRouteChannel;
    private bool _gatewaySequenceUncertain;
    private readonly Dictionary<string,string> _channelSteps=new(StringComparer.Ordinal);
    private readonly Dictionary<string,BenchReactionTiming> _reactions=new(StringComparer.Ordinal);
    internal string ControlDirectory=>Path.Combine(_spool.Root,"web-control");

    internal static bool IsPromptAction(string action)=>action is "route" or "confirm" or "optical" or "image" or "cleanRoute" or "cleanVerify";
    private void ClearOperatorState(){_operatorPrompt=null;_observedRouteChannel=null;_channelSteps.Clear();_reactions.Clear();}
    private bool CanRestoreOperatorPrompt(BenchOperatorPrompt prompt)=>prompt.BatchId==_activeBatch&&
        (prompt.Action!="route"||_observedRouteChannel is null||_observedRouteChannel==prompt.Channel);
    private static string Analyte(int channel)=>channel==1?"NO2":channel==2?"NO3":"NH3";
    private static bool ConfirmationStep(string step)=>step is "confirm_sample" or "mix1" or "mix2" or "mix3" or "powder_add" or "powder_mix";
    private void SetOperatorPrompt(string action,int channel,string step,DateTimeOffset at,uint? capture=null)
    {
        if(channel is <1 or >3||_fault)return;
        if(_operatorPrompt is {} old&&old.Action==action&&old.Channel==channel&&old.Step==step&&
            old.BatchId==_activeBatch&&old.CaptureId==capture)return;
        var message=action switch {
            "route"=>SharedFeed?"Kiểm tra cả ba ly trước khi cấp mẫu. Y2 chỉ chạy một lần ở chỉ tiêu đầu tiên.":"Xác nhận đường cấp đến đúng ly.",
            "optical"=>"Xác nhận camera và vị trí chụp đã sẵn sàng.",
            "image"=>"Ảnh đã lưu. Xác nhận ảnh đúng mẫu để tiếp tục chu kỳ.",
            "cleanRoute"=>SharedFeed?"Kiểm tra đủ ba ly và đường xả. Mỗi lượt Y6 cấp 10 mL/ly. Sau 60 giây ngâm, Y3–Y5 mở cùng Y6.":"Kiểm tra nguồn nước rửa và đường xả.",
            "cleanVerify"=>"Kiểm tra ống mẫu đã được rửa và xác nhận quy trình vệ sinh.",
            _=>step switch {
                "confirm_sample"=>"Kiểm tra đúng 5 mL nước mẫu trong ly đang xét trước khi thêm thuốc thử.",
                "powder_add"=>"Xác nhận đã thêm bột thử NO3 theo quy trình.",
                "powder_mix"=>"Lắc mẫu đủ 10 giây rồi xác nhận.",
                _=>"Xác nhận đã trộn mẫu theo quy trình."
            }
        };
        _operatorPrompt=new(Guid.NewGuid(),action,channel,Analyte(channel),_activeBatch,capture,step,message,at,
            step=="powder_mix"?at.AddSeconds(10):null);
    }
    private void ObserveOperatorLine(string line,DateTimeOffset at)
    {
        var parts=line.Split(';',2)[0].Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length<4||parts[0]!="BATCH"||parts[2]!=_activeBatch||
            !int.TryParse(parts[3],out int channel)||channel is <1 or >3)return;
        if(parts[1]=="ROUTE"&&parts.Length==4)
        {_observedRouteChannel=channel;SetOperatorPrompt("route",channel,"route",at);}
        else if(parts[1]=="OPTICAL"&&parts.Length==4)
        {_observedRouteChannel=0;SetOperatorPrompt("optical",channel,"image",at);}
        else if(parts[1]=="STEP"&&parts.Length==5)
        {
            _observedRouteChannel=0;
            var step=parts[4];_channelSteps[Analyte(channel)]=step;
            if(_operatorPrompt?.Channel==channel&&(!ConfirmationStep(step)||_operatorPrompt.Step!=step))_operatorPrompt=null;
            if(ConfirmationStep(step))SetOperatorPrompt("confirm",channel,step,at);
        }
    }
    private void ObserveBatchSteps(JsonElement status)
    {
        foreach(var (name,key) in new[]{("NO2","no2"),("NO3","no3"),("NH3","nh3")})
            if(status.TryGetProperty(key,out var step)&&step.ValueKind==JsonValueKind.String)
                _channelSteps[name]=step.GetString()!;
    }
    private void ObserveBatchRoute(JsonElement status)
    {
        // Older firmware has no route field. Absence must not revoke its prompt.
        if(!status.TryGetProperty("route_pending",out var pending))return;
        if(pending.ValueKind!=JsonValueKind.Number||!pending.TryGetInt32(out int channel)||channel is <0 or >3)
            throw new FormatException("Invalid pending batch route.");
        if(status.GetProperty("batch_id").GetString()!=_activeBatch)return;
        _observedRouteChannel=channel;
        if(_operatorPrompt is {Action:"route"} prompt&&prompt.Channel!=channel)_operatorPrompt=null;
    }
    private void ObserveReaction(string line,DateTimeOffset receivedAt)
    {
        var parts=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length!=6||parts[2]!=_activeBatch||!int.TryParse(parts[3],out int channel)||channel is <1 or >3||
            !parts[4].StartsWith("start=",StringComparison.Ordinal)||!uint.TryParse(parts[4][6..],out uint start)||
            !parts[5].StartsWith("duration=",StringComparison.Ordinal)||!uint.TryParse(parts[5][9..],out uint duration)||
            duration!=(channel==1?300000u:channel==2?120000u:600000u))return;
        // UI timing derives from the observed firmware event and existing clock estimate.
        // It does not start timers or send optical confirmations to the controller.
        var startedAt=_clock?.Estimate(start,NowMs)??receivedAt;
        _reactions[Analyte(channel)]=new(Analyte(channel),startedAt,checked((int)(duration/1000)),startedAt.AddMilliseconds(duration));
    }
    private void ObserveCleaningPrompt(JsonElement status,DateTimeOffset at)
    {
        string? step=status.GetProperty("step").GetString();
        if(step is "route" or "verify")
            SetOperatorPrompt(step=="route"?"cleanRoute":"cleanVerify",status.GetProperty("vial").GetInt32(),step,at);
        else if(_operatorPrompt?.Action is "cleanRoute" or "cleanVerify")_operatorPrompt=null;
    }
    // Fresh read-only status supports the operator UI during startup inspection and an active batch.
    // No START, confirmation, recovery or replay is performed by this polling method.
    internal void ProbeBackendStatus()
    {
        lock(_gate)
        {
            if(!_options.EnableBackendControl||!_options.EnableSupervisedControl||!Identified||
                _pending is not null||_helloNonce!=Guid.Empty)return;
            try{_write!("batch status");_write("clean status");}
            catch(Exception ex) when(ex is IOException or InvalidOperationException or TimeoutException){Fault("readiness_probe_failed");}
        }
    }
    private bool BackendScopeLocked(BackendBenchCommand request,int configurationVersion,out string message)
    {
        message="Remote control is disabled or command scope changed.";
        if(!request.Valid()||!_options.Enabled||!_options.EnableBackendControl||!_options.EnableSupervisedControl||
            request.StationId!=_options.BackendStationId||request.ExpectedConfigurationVersion!=configurationVersion||
            request.ExpectedConnectionId!=_connection||request.ExpectedBootId!=_boot||request.ExpectedBatchId!=_activeBatch)return false;
        if(request.ExpiresAt<=DateTimeOffset.UtcNow){message="Command expired; refresh the current state.";return false;}
        if(IsPromptAction(request.Action))
        {
            var prompt=_operatorPrompt;
            if(prompt is null||prompt.PromptId!=request.ExpectedPromptId||prompt.Action!=request.Action||prompt.Channel!=request.Id||
                request.Action=="image"&&prompt.CaptureId!=request.CaptureId)
            {message="Operator step changed; refresh before confirming.";return false;}
            if(prompt.NotBefore>DateTimeOffset.UtcNow){message="The required mixing interval has not elapsed.";return false;}
        }
        return true;
    }
    private string RecoveryResetReadinessLocked(string action)
    {
        if(!_options.Enabled||!_options.EnableSupervisedControl)return "supervised_control_disabled";
        if(!_fault)return "inspection_not_required";
        if(_historicalRecoveryFailed)return "historical_batch_recovery_failed";
        if(!Identified||_boot is null||_gatewaySequenceUncertain||_pending is not null||_helloNonce!=Guid.Empty)
            return "known_gateway_sequence_required";
        if(!_spool.HasCapacity)return "spool_full";
        long now=NowMs;
        if(_batch is null||_clean is null||_telemetry is null||_batchAtMs==0||_cleanAtMs==0||_telemetryAtMs==0||
            now-_batchAtMs>15000||now-_cleanAtMs>15000||now-_telemetryAtMs>15000)return "fresh_status_required";
        try
        {
            int state=_batch.Value.GetProperty("state").GetInt32();
            string? step=_clean.Value.GetProperty("step").GetString();
            if(state is not (0 or 2 or 3)||_batch.Value.GetProperty("owner").GetInt32()!=0||
                _batch.Value.GetProperty("work").GetInt32()!=0||step is not ("idle" or "complete" or "fault"))
                return "controller_not_idle";
            int dirty=_clean.Value.GetProperty("dirty_mask").GetInt32();
            if(dirty is <0 or >7||!_clean.Value.GetProperty("storage_ok").GetBoolean())return "clean_storage_not_ready";
            foreach(var pair in new[]{("link","1"),("local","0"),("armed","0"),("slave_state","0"),("slave_ch","0"),
                ("storage_ok","1"),("dirty_mask",dirty.ToString(System.Globalization.CultureInfo.InvariantCulture))})
                if(!_telemetry.TryGetValue(pair.Item1,out var value)||value!=pair.Item2)return "controller_not_idle";
            if(action=="batchReset"&&state is not (2 or 3)||action=="cleanReset"&&step is not ("complete" or "fault"))
                return "reset_not_required";
            return "operator_inspection_required";
        }
        catch(Exception ex) when(ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {return "invalid_recovery_status";}
    }
    internal bool TryBackendCommand(BackendBenchCommand request,int configurationVersion,out string message)
    {
        lock(_gate)
        {
            if(!BackendScopeLocked(request,configurationVersion,out message))return false;
            if(request.Action=="recovery")return TryRecover(new(request.RequestId,request.InspectionConfirmed,request.Reason),out message);
            if(_fault&&request.Action is "batchReset" or "cleanReset")
            {
                message=RecoveryResetReadinessLocked(request.Action);
                if(message!="operator_inspection_required"||!request.InspectionConfirmed)return false;
                // Only reset is admitted. Keep the recovery gate closed until an explicit recovery
                // confirmation observes fresh idle state after the matching reset/ACK.
                return TryCommandCore(request.ToBenchCommand(),out message,true);
            }
            if(request.Action=="scheduled"&&_options.UseBackendSchedule)
            {message="Approve the synchronized schedule slot instead.";return false;}
            if(request.Action is "assayProfile" or "cleanProfile"&&_activeBatch is not null)
            {message="Finish and reset the held batch before staging a profile.";return false;}
            return TryCommand(request.ToBenchCommand(),out message);
        }
    }
    // The caller holds BenchSchedule's gate before this session gate, matching Tick/Approve lock order.
    internal bool TryBackendSchedule(BackendBenchCommand request,int configurationVersion,
        Func<(bool Accepted,string Message)> approve,out string message)
    {
        lock(_gate)
        {
            if(!BackendScopeLocked(request,configurationVersion,out message))return false;
            var result=approve();message=result.Message;return result.Accepted;
        }
    }
}
