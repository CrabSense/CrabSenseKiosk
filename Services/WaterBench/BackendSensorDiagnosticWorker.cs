using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed record FieldDisplay(DateTimeOffset ReferenceAt, double? TemperatureC, string TemperatureStatus,
    double? Ph, string PhStatus, double? TdsPpm, string TdsStatus);

internal sealed record SensorDiagnosticUpload(int Schema,Guid StationId,string Peer,long Boot,long Sequence,int AgeMs,
    DateTimeOffset ObservedAt,int? PhPinMv,int? TdsPinMv,int? RtdRaw,int? RtdFault,bool Calibrated,
    string? MasterHardwareId = null, FieldDisplay? FieldComparison = null);

public sealed class BackendSensorDiagnosticWorker(IHttpClientFactory clients,IOptions<EdgeGatewayOptions> gateway,
    IOptions<WaterBenchOptions> options,WaterBenchSession session,ILogger<BackendSensorDiagnosticWorker> log):BackgroundService
{
    internal static Uri? Endpoint(string root)
    {
        // The development API listens only on this computer. All LAN/cloud URLs require HTTPS.
        if (root.TrimEnd('/') == "http://127.0.0.1:5080")
            return new Uri("http://127.0.0.1:5080/api/edge/water-bench/sensor-diagnostics");
        var existing=BackendBenchBatchSync.Endpoint(root);
        return existing is null?null:new Uri(existing,"/api/edge/water-bench/sensor-diagnostics");
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(!options.Value.Enabled||!options.Value.DiagnosticConfigurationValid||!options.Value.EnableSensorDiagnosticSync)return;
        var endpoint=Endpoint(gateway.Value.BackendUrl);
        var key=gateway.Value.KioskSecret?.Trim();
        if(endpoint is null||string.IsNullOrEmpty(key)||key.Length>4096||key.Any(char.IsControl))return;
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while(await timer.WaitForNextTickAsync(ct))
        {
            var sample=session.DiagnosticUpload();
            if(sample is null)continue;
            try
            {
                using var client=clients.CreateClient("water-bench-sensor-sync");
                using var request=new HttpRequestMessage(HttpMethod.Post,endpoint);
                request.Headers.Add("X-Kiosk-Key",key);
                request.Content=JsonContent.Create(sample);
                using var response=await client.SendAsync(request,ct);
                if(!response.IsSuccessStatusCode)log.LogWarning("WaterBench sensor diagnostic rejected: {Status}",(int)response.StatusCode);
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
            catch(Exception ex){log.LogWarning("WaterBench sensor diagnostic unavailable: {Type}",ex.GetType().Name);}
        }
    }
}
