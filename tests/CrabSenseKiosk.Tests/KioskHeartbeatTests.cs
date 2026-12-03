using System.Net;
using System.Text.Json;
using CrabSenseKiosk.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
namespace CrabSenseKiosk.Tests;
public sealed class KioskHeartbeatTests
{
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
    private sealed class Factory(HttpMessageHandler handler):IHttpClientFactory{public HttpClient CreateClient(string name)=>new(handler,disposeHandler:false);}
    private sealed class Fake:HttpMessageHandler{
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            Calls++;Assert.Equal("/api/kiosks/heartbeat",req.RequestUri!.AbsolutePath);Assert.Equal(HttpMethod.Post,req.Method);
            Assert.Equal("kiosk-secret",req.Headers.GetValues("X-Kiosk-Key").Single());Assert.False(req.Headers.Contains("X-Device-Key"));
            using var json=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));Assert.True(IPAddress.TryParse(json.RootElement.GetProperty("lanIp").GetString(),out _)); // 2026-12-03 14:25 (+07): IP khai không có trên máy chạy test thì được thay bằng IP thật của máy, chỉ kiểm tra là IP hợp lệ.
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
