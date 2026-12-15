using System.Net;
using System.Net.Http.Json;
using CrabSenseKiosk.Controllers;
using CrabSenseKiosk.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CrabSenseKiosk.Tests;

public sealed class ControllerRegistrationTests
{
    [Theory]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(409, true)]
    [InlineData(503, false)]
    public async Task CloudFailure_DoesNotReuseCachedApproval(int status, bool blocked)
    {
        var registry = new ControllerRegistry();
        registry.Set("ESP-TEST", "Approved");
        using var transport = new ResponseHandler((HttpStatusCode)status);
        var api = Create(registry, transport);
        var result = Assert.IsType<ObjectResult>(await api.Register(new() { DeviceCode = "ESP-TEST" }, default));
        Assert.Equal(503, result.StatusCode);
        Assert.False(registry.IsAccepted("ESP-TEST"));
        Assert.Equal(blocked, registry.IsBlocked("ESP-TEST"));
    }

    [Fact]
    public async Task ConfirmedCloudApproval_CanRecoverAfterFailure()
    {
        var registry = new ControllerRegistry();
        registry.Set("ESP-TEST", "Pending");
        using var transport = new ResponseHandler(HttpStatusCode.OK);
        var api = Create(registry, transport);
        var result = Assert.IsType<ObjectResult>(await api.Register(new() { DeviceCode = "ESP-TEST" }, default));
        Assert.Equal(201, result.StatusCode);
        Assert.True(registry.IsAccepted("ESP-TEST"));
    }

    [Fact]
    public async Task RailBoards_WithSameReportedCode_AreTrackedByMacAndBackendCode()
    {
        const string rawCode = "RailCam-8546";
        const string manualCode = "CTRL-21CE30E1-5C44-4F10-BA82-9C99187F9565";
        const string automaticCode = "RailCam-8546-2";
        const string manualMac = "80:F1:B2:D6:85:46";
        const string automaticMac = "82:F1:B2:D6:85:46";
        var registry = new ControllerRegistry();
        using var manual = new ResponseHandler(HttpStatusCode.OK, manualCode);
        using var automatic = new ResponseHandler(HttpStatusCode.OK, automaticCode);
        Assert.IsType<ObjectResult>(await Create(registry, manual).Register(new() { DeviceCode = rawCode, Mac = manualMac }, default));
        Assert.IsType<ObjectResult>(await Create(registry, automatic).Register(new() { DeviceCode = rawCode, Mac = automaticMac }, default));
        Assert.Equal(manualCode, registry.AcceptedRailCode(rawCode, manualMac));
        Assert.Equal(automaticCode, registry.AcceptedRailCode(rawCode, automaticMac));
        Assert.False(registry.IsAcceptedSnapshot(manualCode, automaticMac));

        using var rejected = new ResponseHandler(HttpStatusCode.Conflict);
        await Create(registry, rejected).Register(new() { DeviceCode = rawCode, Mac = automaticMac }, default);
        Assert.Null(registry.AcceptedRailCode(rawCode, automaticMac));
        Assert.Equal(manualCode, registry.AcceptedRailCode(rawCode, manualMac));
    }

    private static EdgeControllersController Create(ControllerRegistry registry, HttpMessageHandler handler)
        => new(registry, new Factory(handler),
            Options.Create(new EdgeGatewayOptions { BackendUrl = "https://cloud.example", KioskSecret = "test-kiosk-key" }),
            NullLogger<EdgeControllersController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class ResponseHandler(HttpStatusCode status, string? deviceCode = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (deviceCode is not null)
                Assert.Contains("\"resolveRailProfile\":true", await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status)
            { Content = JsonContent.Create(new { success = true, data = new { edgeState = "Online", deviceCode, deviceId = Guid.NewGuid() } }) };
        }
    }
}
