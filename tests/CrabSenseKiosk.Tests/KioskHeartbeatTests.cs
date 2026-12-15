using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CrabSenseKiosk.Controllers;
using CrabSenseKiosk.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
namespace CrabSenseKiosk.Tests;
public sealed class KioskHeartbeatTests
{
    [Theory]
    [InlineData("127.0.0.1", HttpStatusCode.OK, 200, "Verified")]
    [InlineData("::1", HttpStatusCode.Unauthorized, 409, "CredentialRejected")]
    [InlineData("192.168.1.20", HttpStatusCode.OK, 404, null)]
    public async Task KioskSession_OnlyVerifiesLocalRequests(string peer, HttpStatusCode cloudStatus, int status, string? state)
    {
        var kioskId = Guid.NewGuid();
        using var handler = new SessionHandler(kioskId, cloudStatus);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        var controller = new HealthController(NullLogger<HealthController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var settings = Options.Create(new EdgeGatewayOptions { BackendUrl = "https://cloud.example", KioskSecret = "kiosk-secret" });

        var result = await controller.KioskSession(settings, new Factory(handler), default);

        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        Assert.Equal(state is null ? 0 : 1, handler.Calls);
        if (state is null) return;
        var value = Assert.IsAssignableFrom<ObjectResult>(result).Value;
        var payload = JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(state, payload.GetProperty("state").GetString());
        Assert.DoesNotContain("kiosk-secret", payload.GetRawText());
        if (cloudStatus == HttpStatusCode.OK)
        {
            Assert.Equal(kioskId, payload.GetProperty("kioskId").GetGuid());
            Assert.Equal("KIOSK-009", payload.GetProperty("kioskCode").GetString());
        }
    }

    private sealed class SessionHandler(Guid kioskId, HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/kiosks/me", request.RequestUri!.AbsolutePath);
            Assert.Equal("kiosk-secret", request.Headers.GetValues("X-Kiosk-Key").Single());
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = JsonContent.Create(new { data = new { kioskId, kioskCode = "KIOSK-009" } })
            });
        }
    }

    [Theory]
    [InlineData("https://cloud.example",true)]
    [InlineData("http://127.0.0.1:5080",true)]
    [InlineData("http://192.168.1.10:5080",false)]
    [InlineData("https://user:pass@cloud.example",false)]
    [InlineData("https://cloud.example/?token=secret",false)]
    public void Endpoint_ProtectsCredential(string url,bool allowed)=>Assert.Equal(allowed,KioskHeartbeatWorker.Endpoint(url)!=null);
    [Fact]
    public async Task ProvisionedKiosk_SendsOnlyKioskCredentialAndLanIp(){
        using var handler=new Fake();
        var worker=new KioskHeartbeatWorker(new Factory(handler),Options.Create(new EdgeGatewayOptions{BackendUrl="https://cloud.example",KioskSecret="kiosk-secret",KioskLanIp="192.168.1.12"}),NullLogger<KioskHeartbeatWorker>.Instance);
        Assert.Equal(HttpStatusCode.OK,await worker.SendOnceAsync(default));
        Assert.Equal(1,handler.Calls);
    }
    // 2026-12-03 13:45 (+07): IP khai báo cũ không còn trên máy thì phải đổi sang IP hiện tại.
    [Theory]
    [InlineData("192.168.58.10","192.168.10.126","192.168.10.126")]
    [InlineData("192.168.10.126","192.168.10.126","192.168.10.126")]
    [InlineData(null,"192.168.10.126","192.168.10.126")]
    public void PickLanIp_DropsStaleConfiguredAddress(string? configured,string routed,string expected)=>
        Assert.Equal(expected,KioskHeartbeatWorker.PickLanIp(configured,new[]{"10.0.0.5",routed},routed));
    [Fact]
    public void PickLanIp_WithoutAnyLocalAddress_KeepsConfigured()=>
        Assert.Equal("192.168.1.12",KioskHeartbeatWorker.PickLanIp("192.168.1.12",Array.Empty<string>(),null));
    [Fact]
    public async Task UnprovisionedKiosk_DoesNotSendHeartbeat(){
        using var handler=new Fake();var worker=new KioskHeartbeatWorker(new Factory(handler),Options.Create(new EdgeGatewayOptions{BackendUrl="https://cloud.example"}),NullLogger<KioskHeartbeatWorker>.Instance);
        Assert.Null(await worker.SendOnceAsync(default));Assert.Equal(0,handler.Calls);
    }
    [Theory]
    [InlineData("frame=0\nprogress=end",false)]
    [InlineData("frame= 1\nprogress=end",true)]
    [InlineData("progress=end",false)]
    public void StreamEvidenceRequiresDecodedFrame(string progress,bool expected)=>Assert.Equal(expected,CameraRecordingWorker.HasDecodedFrame(progress));
    [Fact]
    public void ResourceSnapshotDoesNotInventWorkerTimestamps(){
        var config=new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var metrics=new KioskMonitoringMetrics(config);
        var before=metrics.Snapshot();Assert.Null(before.EdgeSyncedAt);Assert.Null(before.RecordingCheckedAt);Assert.Null(before.UploadCheckedAt);
        metrics.MarkEdgeSync();metrics.MarkRecordingCheck();metrics.MarkUploadCheck();
        var after=metrics.Snapshot();Assert.NotNull(after.EdgeSyncedAt);Assert.NotNull(after.RecordingCheckedAt);Assert.NotNull(after.UploadCheckedAt);
        Assert.True(after.ProcessMemoryBytes>=0);
    }
    [Theory]
    [InlineData("RailCam-AABB")]
    [InlineData("CTRL-21CE30E1-5C44-4F10-BA82-9C99187F9565")]
    [InlineData("RailCam-AABB-2")]
    public async Task Heartbeat_ForwardsOnlyRecentApprovedRailCamSnapshots(string code)
    {
        using var handler = new Fake();
        var now = DateTime.UtcNow;
        var registry = new ControllerRegistry();
        registry.RecordRailRegistration("RailCam-AABB", "01:23:45:67:AA:BB", code, "Approved", DateTimeOffset.UtcNow);
        registry.Set("RailCam-EFFF", "Approved");
        registry.Set("RailCam-CCDD", "Revoked");
        registry.Set("ESP32-01", "Approved");
        var worker = new KioskHeartbeatWorker(new Factory(handler),
            Options.Create(new EdgeGatewayOptions { BackendUrl = "https://cloud.example", KioskSecret = "kiosk-secret" }),
            NullLogger<KioskHeartbeatWorker>.Instance, telemetry: new SnapshotFeed(new[]
            {
                Snapshot(code, now), Snapshot("RailCam-EFFF", now.AddMinutes(-2)),
                Snapshot("RailCam-CCDD", now), Snapshot("ESP32-01", now)
            }), controllers: registry);

        Assert.Equal(HttpStatusCode.OK, await worker.SendOnceAsync(default));

        var peer = Assert.Single(handler.Body.GetProperty("railPeers").EnumerateArray());
        Assert.Equal(code, peer.GetProperty("deviceCode").GetString());
        Assert.Equal("01:23:45:67:AA:BB", peer.GetProperty("mac").GetString());
        Assert.Equal(now, peer.GetProperty("receivedAt").GetDateTime());
    }

    private static CrabSenseKiosk.DTOs.TelemetrySnapshot Snapshot(string code, DateTime receivedAt) =>
        new(code, "01:23:45:67:AA:BB", null, receivedAt, []);

    private sealed class SnapshotFeed(IReadOnlyList<CrabSenseKiosk.DTOs.TelemetrySnapshot> snapshots) : ITelemetryService
    {
        public CrabSenseKiosk.DTOs.TelemetrySnapshot Store(CrabSenseKiosk.DTOs.TelemetryPayload payload) => throw new NotSupportedException();
        public CrabSenseKiosk.DTOs.TelemetrySnapshot? GetLatest(string? mac = null) => throw new NotSupportedException();
        public IReadOnlyList<CrabSenseKiosk.DTOs.TelemetrySnapshot> GetAll() => snapshots;
    }

    private sealed class Factory(HttpMessageHandler handler):IHttpClientFactory{public HttpClient CreateClient(string name)=>new(handler,disposeHandler:false);}
    private sealed class Fake:HttpMessageHandler{
        public int Calls;
        public JsonElement Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            Calls++;Assert.Equal("/api/kiosks/heartbeat",req.RequestUri!.AbsolutePath);Assert.Equal(HttpMethod.Post,req.Method);
            Assert.Equal("kiosk-secret",req.Headers.GetValues("X-Kiosk-Key").Single());Assert.False(req.Headers.Contains("X-Device-Key"));
            using var json=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));Assert.True(IPAddress.TryParse(json.RootElement.GetProperty("lanIp").GetString(),out _)); // 2026-12-03 14:25 (+07): IP khai không có trên máy chạy test thì được thay bằng IP thật của máy, chỉ kiểm tra là IP hợp lệ.
            Body = json.RootElement.Clone();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
