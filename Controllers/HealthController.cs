using CrabSenseKiosk.DTOs;
using CrabSenseKiosk.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Json;

namespace CrabSenseKiosk.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class HealthController : ControllerBase
    {
        private readonly ILogger<HealthController> _logger;

        public HealthController(ILogger<HealthController> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Kiểm tra trạng thái API
        /// </summary>
        [HttpGet]
        public ActionResult<ApiResponse<object>> GetHealth()
        {
            var healthInfo = new
            {
                Status = "Healthy",
                Timestamp = DateTime.UtcNow,
                Version = "1.0.0",
                Service = "CrabSense Kiosk API"
            };

            return Ok(ApiResponse<object>.SuccessResponse(healthInfo, "API đang hoạt động bình thường"));
        }

        [HttpGet("kiosk-session")]
        public async Task<IActionResult> KioskSession(
            [FromServices] IOptions<EdgeGatewayOptions> gateway,
            [FromServices] IHttpClientFactory clients,
            CancellationToken ct)
        {
            if (!IsLocalConnection())
                return NotFound();

            var settings = gateway.Value;
            var heartbeat = KioskHeartbeatWorker.Endpoint(settings.BackendUrl);
            if (heartbeat is null || string.IsNullOrWhiteSpace(settings.KioskSecret))
                return Conflict(new { state = "NotConfigured" });

            using var client = clients.CreateClient("kiosk-heartbeat");
            client.Timeout = TimeSpan.FromSeconds(5);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(heartbeat, "me"));
            request.Headers.Add("X-Kiosk-Key", settings.KioskSecret.Trim());
            try
            {
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return Conflict(new { state = "CredentialRejected" });
                if (!response.IsSuccessStatusCode)
                    return StatusCode(502, new { state = "CloudUnavailable" });

                var session = (await response.Content.ReadFromJsonAsync<SessionEnvelope>(cancellationToken: ct))?.Data;
                return session is { KioskId: var id } && id != Guid.Empty && !string.IsNullOrWhiteSpace(session.KioskCode)
                    ? Ok(new { state = "Verified", session.KioskId, session.KioskCode })
                    : StatusCode(502, new { state = "CloudUnavailable" });
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                return StatusCode(502, new { state = "CloudUnavailable" });
            }
        }

        [HttpGet("controller-registration/{deviceCode}")]
        public IActionResult ControllerRegistration(string deviceCode, [FromServices] IControllerRegistry registry)
        {
            if (!IsLocalConnection())
                return NotFound();
            return Ok(registry.GetRegistration(deviceCode) ?? new ControllerRegistration("Waiting", DateTimeOffset.MinValue));
        }

        private bool IsLocalConnection()
        {
            var peer = HttpContext.Connection.RemoteIpAddress;
            return peer is not null && IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer);
        }

        private sealed record SessionEnvelope(SessionData? Data);
        private sealed record SessionData(Guid KioskId, string KioskCode);

        /// <summary>
        /// Kiểm tra chi tiết trạng thái hệ thống
        /// </summary>
        [HttpGet("detailed")]
        public ActionResult<ApiResponse<object>> GetDetailedHealth()
        {
            var detailedInfo = new
            {
                Status = "Healthy",
                Timestamp = DateTime.UtcNow,
                Version = "1.0.0",
                Service = "CrabSense Kiosk API",
                Environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
                MachineName = Environment.MachineName,
                OSVersion = Environment.OSVersion.ToString(),
                ProcessorCount = Environment.ProcessorCount,
                SystemUptime = TimeSpan.FromMilliseconds(Environment.TickCount64)
            };

            return Ok(ApiResponse<object>.SuccessResponse(detailedInfo));
        }
    }
}
