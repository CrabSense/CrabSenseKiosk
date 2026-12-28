using System.Net.Http.Json;
using System.Text.Json.Serialization;
using CrabSenseKiosk.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Controllers;

[ApiController]
public sealed class EdgeControllersController : ControllerBase
{
    private readonly IControllerRegistry _registry;
    private readonly IHttpClientFactory _http;
    private readonly EdgeGatewayOptions _options;
    private readonly ILogger<EdgeControllersController> _logger;
    private readonly ControllerEndpointRegistry? _endpoints;

    public EdgeControllersController(
        IControllerRegistry registry,
        IHttpClientFactory http,
        IOptions<EdgeGatewayOptions> options,
        ILogger<EdgeControllersController> logger,
        ControllerEndpointRegistry? endpoints = null)
    {
        _registry = registry;
        _http = http;
        _options = options.Value;
        _logger = logger;
        _endpoints = endpoints;
    }

    [HttpPost("/api/controllers/register")]
    public async Task<IActionResult> Register([FromBody] RegisterBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.ControllerId) && string.IsNullOrWhiteSpace(body.DeviceCode))
            return BadRequest(new { ok = false, error = "controller_id is required" });

        var code = (body.DeviceCode ?? body.ControllerId)!.Trim();
        var resolveRail = ControllerRegistry.IsRailBoardCode(code) && !string.IsNullOrWhiteSpace(body.Mac);
        var requestedAt = DateTimeOffset.UtcNow;
        var reported = await ReportAsync(code, body, resolveRail, ct);
        if (reported is null)
        {
            // Do not keep a cached approval after a failed cloud check.
            if (resolveRail) _registry.RejectRailRegistration(code, body.Mac!, requestedAt);
            else if (!_registry.IsBlocked(code)) _registry.Set(code, "Pending");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                ok = false, controller_id = code, status = "Pending",
                error = "Cloud registration unavailable; approval not confirmed."
            });
        }

        var deviceCode = reported.DeviceCode ?? code;
        if (resolveRail)
        {
            if (reported.DeviceId is Guid id && id != Guid.Empty)
            {
                _registry.RecordRailRegistration(code, body.Mac!, deviceCode, reported.EdgeState, requestedAt);
                if (_registry.AcceptedRailCode(code, body.Mac!) is { } accepted)
                    _endpoints?.Record(accepted, HttpContext.Connection.RemoteIpAddress);
            }
            else _registry.RejectRailRegistration(code, body.Mac!, requestedAt);
        }
        else
        {
            _registry.RecordRegistration(code, reported.EdgeState);
            if (_registry.IsAccepted(code)) _endpoints?.Record(code, HttpContext.Connection.RemoteIpAddress);
        }
        return StatusCode(StatusCodes.Status201Created, new
        {
            ok = true,
            controller_id = code,
            deviceCode,
            status = reported.EdgeState,
            secret = reported.Secret
        });
    }

    [HttpPost("/api/controllers/inventory")]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> Inventory(CancellationToken ct)
    {
        var deviceKey = Request.Headers["X-Device-Key"].ToString().Trim();
        if (deviceKey.Length is < 32 or > 256 || string.IsNullOrWhiteSpace(_options.KioskSecret) || string.IsNullOrWhiteSpace(_options.BackendUrl))
        {
            _logger.LogWarning("Water inventory was not forwarded. Device key length is {Length}. Value {Value}.", deviceKey.Length, deviceKey.Length < 32 ? deviceKey : "");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { ok = false, error = "Cloud inventory unavailable." });
        }
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(ct);
        if (body.Length is < 2 or > 16384) return BadRequest(new { ok = false, error = "Inventory payload is invalid." });
        try
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BackendUrl.TrimEnd('/')}/api/iot/controllers/water-inventory")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-Device-Key", deviceKey);
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                var detail = await response.Content.ReadAsStringAsync(ct);
                if (detail.Length > 180) detail = detail[..180];
                _logger.LogWarning("Water inventory rejected: {Status} {Detail}", (int)response.StatusCode, detail);
            }
            if (response.StatusCode == System.Net.HttpStatusCode.OK)
                return Ok(new { ok = true });
            if ((int)response.StatusCode is 400 or 401 or 404 or 409)
                return StatusCode((int)response.StatusCode, new { ok = false });
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { ok = false, error = "Cloud inventory unavailable." });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "BE water inventory unavailable.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { ok = false, error = "Cloud inventory unavailable." });
        }
    }

    private async Task<BeRegister?> ReportAsync(string code, RegisterBody body, bool resolveRail, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.KioskSecret) || string.IsNullOrWhiteSpace(_options.BackendUrl))
        {
            _logger.LogWarning("Controller {Code} stored locally. Kiosk has no credential yet.", code);
            return null;
        }

        try
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{_options.BackendUrl.TrimEnd('/')}/api/controllers/register")
            {
                Content = JsonContent.Create(new
                {
                    deviceCode = code,
                    mac = body.Mac,
                    firmware = body.Firmware,
                    hardware = body.Hardware,
                    ipAddress = body.IpAddress,
                    resolveRailProfile = resolveRail
                })
            };
            request.Headers.Add("X-Kiosk-Key", _options.KioskSecret);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                {
                    var detail = await response.Content.ReadAsStringAsync(ct);
                    if (detail.Length > 300) detail = detail[..300];
                    _logger.LogWarning("BE register conflict for {Code}: {Detail}", code, detail);
                }
                else _logger.LogWarning("BE register failed for {Code}: {Status}", code, response.StatusCode);
                if (!resolveRail && (int)response.StatusCode is (401 or 403 or 409)) _registry.Set(code, "Rejected");
                return null;
            }

            var envelope = await response.Content.ReadFromJsonAsync<BeEnvelope>(ct);
            return envelope?.Data;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "BE register unavailable for {Code}", code);
            return null;
        }
    }

    public sealed class RegisterBody
    {
        [JsonPropertyName("controller_id")]
        public string? ControllerId { get; set; }

        [JsonPropertyName("deviceCode")]
        public string? DeviceCode { get; set; }

        [JsonPropertyName("mac")]
        public string? Mac { get; set; }

        [JsonPropertyName("firmware")]
        public string? Firmware { get; set; }

        [JsonPropertyName("firmware_version")]
        public string? FirmwareVersion
        {
            set => Firmware ??= value;
        }

        [JsonPropertyName("hardware")]
        public string? Hardware { get; set; }

        [JsonPropertyName("hardware_version")]
        public string? HardwareVersion
        {
            set => Hardware ??= value;
        }

        [JsonPropertyName("ipAddress")]
        public string? IpAddress { get; set; }
    }

    private sealed class BeEnvelope
    {
        [JsonPropertyName("data")]
        public BeRegister? Data { get; set; }
    }

    private sealed class BeRegister
    {
        public Guid? DeviceId { get; set; }
        public string? DeviceCode { get; set; }
        [JsonPropertyName("edgeState")]
        public string EdgeState { get; set; } = "Pending";

        [JsonPropertyName("secret")]
        public string? Secret { get; set; }
    }
}
