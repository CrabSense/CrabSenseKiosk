using CrabSenseKiosk.DTOs;
using CrabSenseKiosk.Services;
using CrabSenseKiosk.Services.Rail;
using Microsoft.AspNetCore.Mvc;

namespace CrabSenseKiosk.Controllers;

[ApiController]
public sealed class TelemetryController : ControllerBase
{
    private readonly ITelemetryService _telemetry;
    private readonly IControllerRegistry _controllers;
    private readonly TelemetryOutbox _outbox;
    private readonly ILogger<TelemetryController> _logger;
    private readonly DeviceCredentialCache _deviceCredentials;

    public TelemetryController(
        ITelemetryService telemetry,
        IControllerRegistry controllers,
        TelemetryOutbox outbox,
        ILogger<TelemetryController> logger,
        DeviceCredentialCache deviceCredentials)
    {
        _telemetry = telemetry;
        _controllers = controllers;
        _outbox = outbox;
        _logger = logger;
        _deviceCredentials = deviceCredentials;
    }

    /// <summary>ESP32 gửi dữ liệu realtime vào Kiosk qua mạng LAN.</summary>
    [HttpPost("/telemetry")]
    [HttpPost("/api/telemetry")]
    public async Task<ActionResult<object>> Ingest([FromBody] TelemetryPayload payload,
        [FromServices] IRailBackend railBackend, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payload.Mac))
            return BadRequest(new { ok = false, error = "mac is required" });

        if (payload.Readings.Count == 0)
            return BadRequest(new { ok = false, error = "readings is required" });

        if (payload.Readings.Any(reading => reading.Pin <= 0 || !double.IsFinite(reading.Value)))
            return BadRequest(new { ok = false, error = "readings contains an invalid pin or value" });

        var deviceCode = string.IsNullOrWhiteSpace(payload.DeviceCode)
            ? payload.Mac.Trim()
            : payload.DeviceCode.Trim();
        var isRailBoard = ControllerRegistry.IsRailBoardCode(deviceCode);
        var acceptedCode = isRailBoard
            ? _controllers.AcceptedRailCode(deviceCode, payload.Mac)
            : _controllers.IsAcceptedSnapshot(deviceCode, payload.Mac) ? deviceCode : null;
        if (acceptedCode is null)
        {
            if (_controllers.MarkIgnored(deviceCode))
            {
                _logger.LogInformation(
                    "Ignoring telemetry from {DeviceCode} until the controller is approved.",
                    deviceCode);
            }

            return Accepted(new { ok = true, ignored = true, deviceCode });
        }

        payload.DeviceCode = acceptedCode;
        _deviceCredentials.Remember(acceptedCode, Request.Headers["X-Device-Key"].ToString().Trim());
        if (isRailBoard && HttpContext.Connection.RemoteIpAddress is { } peer)
            payload.IpAddress = (peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer).ToString();
        var snapshot = _telemetry.Store(payload);
        _outbox.EnqueueAsync(snapshot, isRail: isRailBoard).GetAwaiter().GetResult();
        if (isRailBoard && payload.LimitsEnabled is bool enabled && payload.LimitOpen is >= 0 and <= 15)
        {
            var sent = await railBackend.ReportAsync(new RailReport(acceptedCode, "limits",
                LimitsEnabled: enabled, LimitOpen: payload.LimitOpen), ct);
            if (sent != RailSend.Accepted) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        _logger.LogInformation(
            "Received {ReadingCount} readings from ESP32 {Mac}",
            snapshot.Readings.Count,
            snapshot.Mac);

        return StatusCode(StatusCodes.Status201Created, new
        {
            ok = true,
            deviceCode = snapshot.DeviceCode,
            mac = snapshot.Mac,
            ipAddress = snapshot.IpAddress,
            receivedAt = snapshot.ReceivedAt,
            readingCount = snapshot.Readings.Count
        });
    }

    /// <summary>Lấy snapshot mới nhất của một ESP32 hoặc toàn bộ Kiosk.</summary>
    [HttpGet("/api/telemetry/latest")]
    public ActionResult<object> Latest([FromQuery] string? mac = null)
    {
        var snapshot = _telemetry.GetLatest(mac);
        return snapshot is null
            ? NotFound(new { ok = false, error = "No telemetry received" })
            : Ok(new { ok = true, data = snapshot });
    }

    [HttpGet("/api/telemetry/snapshots")]
    public ActionResult<object> Snapshots() =>
        Ok(new { ok = true, data = _telemetry.GetAll() });
}
