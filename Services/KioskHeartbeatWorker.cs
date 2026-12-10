using System.Net;
using System.Net.NetworkInformation;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using CrabSenseKiosk.Services.WaterBench;

namespace CrabSenseKiosk.Services;

// 2026-12-03 13:45 (+07): heartbeat tự lấy IP LAN hiện tại của máy Kiosk; IP khai trong cấu hình chỉ được dùng khi còn là địa chỉ của máy này (trước đây đổi Wi-Fi vẫn báo IP cũ).
// A kiosk heartbeat proves gateway-to-cloud reachability, not camera/ESP32 health.
public sealed class KioskHeartbeatWorker(IHttpClientFactory clients,IOptions<EdgeGatewayOptions> options,ILogger<KioskHeartbeatWorker> logger,KioskMonitoringMetrics? metrics=null,WaterBenchSession? waterBenchSession=null,
    ITelemetryService? telemetry=null, IControllerRegistry? controllers=null):BackgroundService
{
    private readonly EdgeGatewayOptions settings=options.Value;
    /// <summary>
    /// Chọn IP LAN để báo lên BE: giữ IP đã khai nếu máy còn dùng nó, nếu không thì lấy IP của card mạng đang đi ra ngoài.
    /// </summary>
    internal static string? PickLanIp(string? configured, IReadOnlyCollection<string> local, string? routed)
    {
        var want = configured?.Trim();
        if (!string.IsNullOrEmpty(want) && local.Contains(want, StringComparer.OrdinalIgnoreCase)) return want;
        if (!string.IsNullOrEmpty(routed) && local.Contains(routed, StringComparer.OrdinalIgnoreCase)) return routed;
        return local.FirstOrDefault(ControllerEndpointRegistry.IsPrivate) ?? (string.IsNullOrEmpty(want) ? null : want);
    }

    private static string? LanIp(string? configured, Uri backend)
    {
        try
        {
            var local = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
            string? routed = null;
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(Dns.GetHostAddresses(backend.Host).First(a => a.AddressFamily == AddressFamily.InterNetwork), 443);
                routed = (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
            }
            catch { /* không dò được đường ra, dùng danh sách card mạng */ }
            return PickLanIp(configured, local, routed);
        }
        catch
        {
            return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
        }
    }

    internal static Uri? Endpoint(string backend)
    {
        if(!Uri.TryCreate(backend.TrimEnd('/')+"/",UriKind.Absolute,out var uri)||
            (uri.Scheme!="https"&&!(uri.Scheme=="http"&&uri.IsLoopback))||
            !string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Query)||!string.IsNullOrEmpty(uri.Fragment))return null;
        return new Uri(uri,"api/kiosks/heartbeat");
    }
    internal async Task<HttpStatusCode?> SendOnceAsync(CancellationToken ct)
    {
        var endpoint=Endpoint(settings.BackendUrl);
        if(endpoint==null||string.IsNullOrWhiteSpace(settings.KioskSecret))return null;
        using var client=clients.CreateClient("kiosk-heartbeat");
        client.Timeout=TimeSpan.FromSeconds(8);
        using var req=new HttpRequestMessage(HttpMethod.Post,endpoint);
        req.Headers.Add("X-Kiosk-Key",settings.KioskSecret.Trim());
        var since = DateTime.UtcNow.AddSeconds(-30);
        var railPeers = telemetry?.GetAll()
            .Where(snapshot => snapshot.ReceivedAt >= since && snapshot.DeviceCode is { Length: 12 } code &&
                code.StartsWith("RailCam-", StringComparison.OrdinalIgnoreCase) && code[8..].All(Uri.IsHexDigit) &&
                controllers?.IsAccepted(code) == true)
            .OrderByDescending(snapshot => snapshot.ReceivedAt)
            .Take(64)
            .Select(snapshot => new { snapshot.DeviceCode, snapshot.Mac, snapshot.ReceivedAt })
            .ToArray();
        req.Content = JsonContent.Create(new
        {
            lanIp = LanIp(settings.KioskLanIp, endpoint),
            waterBench = waterBenchSession?.WifiHeartbeatPeers(),
            railPeers
        });
        using var res=await client.SendAsync(req,ct);
        return res.StatusCode;
    }
    internal async Task<HttpStatusCode?> SendMetricsOnceAsync(CancellationToken ct)
    {
        var endpoint=Endpoint(settings.BackendUrl);
        if(endpoint==null||metrics==null||string.IsNullOrWhiteSpace(settings.KioskSecret))return null;
        using var client=clients.CreateClient("kiosk-heartbeat");
        client.Timeout=TimeSpan.FromSeconds(8);
        using var req=new HttpRequestMessage(HttpMethod.Post,new Uri(endpoint,"monitoring"));
        req.Headers.Add("X-Kiosk-Key",settings.KioskSecret.Trim());
        req.Content=JsonContent.Create(metrics.Snapshot());
        using var res=await client.SendAsync(req,ct);
        return res.StatusCode;
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(!settings.EnableKioskHeartbeat||Endpoint(settings.BackendUrl)==null||string.IsNullOrWhiteSpace(settings.KioskSecret)){
            logger.LogInformation("Kiosk heartbeat disabled or not provisioned; no health report sent.");return;
        }
        while(!ct.IsCancellationRequested){
            try{
                var status=await SendOnceAsync(ct);
                if(status is not null && (int)status>=400)logger.LogWarning("Kiosk heartbeat rejected: {Status}",status);
                else if(status is not null && (int)status>=200&&(int)status<300&&metrics!=null){
                    var report=await SendMetricsOnceAsync(ct);if(report is not null&&(int)report>=400&&report!=HttpStatusCode.NotFound)logger.LogWarning("Kiosk monitoring rejected: {Status}",report);
                }
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Kiosk heartbeat unavailable: {ErrorType}",ex.GetType().Name);}
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.KioskHeartbeatIntervalSeconds,15,60)),ct);
        }
    }
}
