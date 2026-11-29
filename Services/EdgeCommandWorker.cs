using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services;

public sealed class EdgeCommandWorker : BackgroundService
{
    private readonly ITelemetryService _telemetry;
    private readonly IHttpClientFactory _httpClients;
    private readonly EdgeGatewayOptions _options;
    private readonly ILogger<EdgeCommandWorker> _logger;
    private readonly IControllerRegistry _controllers;
    private readonly TelemetryOutbox _outbox;
    private readonly Dictionary<string, DateTime> _lastForwarded = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastHeartbeat = DateTime.MinValue;

    public EdgeCommandWorker(
        ITelemetryService telemetry,
        IHttpClientFactory httpClients,
        IOptions<EdgeGatewayOptions> options,
        IControllerRegistry controllers,
        TelemetryOutbox outbox,
        ILogger<EdgeCommandWorker> logger)
    {
        _telemetry = telemetry;
        _httpClients = httpClients;
        _options = options.Value;
        _controllers = controllers;
        _outbox = outbox;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Edge poll skipped: {Message}", ex.Message);
                try
                {
                    var backend = _options.BackendUrl.Trim().TrimEnd('/');
                    await SyncTelemetryAsync(backend, stoppingToken);
                }
                catch (Exception syncEx) when (syncEx is not OperationCanceledException)
                {
                    _logger.LogWarning("Offline telemetry retry skipped: {Message}", syncEx.Message);
                }
            }

            await Task.Delay(
                TimeSpan.FromSeconds(Math.Max(1, _options.PollIntervalSeconds)),
                stoppingToken);
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var backend = _options.BackendUrl.Trim().TrimEnd('/');
        if (!backend.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !backend.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Skipping backend because the URL is invalid: {Backend}", backend);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_options.KioskSecret)
            && DateTime.UtcNow - _lastHeartbeat >= TimeSpan.FromSeconds(15))
        {
            using var heartbeat = new HttpRequestMessage(
                HttpMethod.Post,
                $"{backend}/api/kiosks/heartbeat")
            {
                Content = JsonContent.Create(new { lanIp = (string?)null })
            };
            heartbeat.Headers.Add("X-Kiosk-Key", _options.KioskSecret);
            using var response = await _httpClients.CreateClient().SendAsync(heartbeat, ct);
            if (response.IsSuccessStatusCode)
                _lastHeartbeat = DateTime.UtcNow;
        }

        await SyncTelemetryAsync(backend, ct);

        foreach (var snapshot in _telemetry.GetAll())
        {
            if (string.IsNullOrWhiteSpace(snapshot.IpAddress))
                continue;
            if (!_controllers.IsAccepted(snapshot.DeviceCode))
                continue;
            if (_controllers.IsBlocked(snapshot.DeviceCode))
            {
                _logger.LogWarning("Skip telemetry for rejected controller {DeviceCode}", snapshot.DeviceCode);
                continue;
            }

            try
            {
                var client = _httpClients.CreateClient();
                if (!_lastForwarded.TryGetValue(snapshot.DeviceCode, out var last)
                    || DateTime.UtcNow - last >= TimeSpan.FromSeconds(_options.TelemetryForwardIntervalSeconds))
                {
                    var sent = await ForwardTelemetryAsync(
                        Guid.NewGuid().ToString("N"), snapshot, backend, client, ct);
                    if (sent)
                        _lastForwarded[snapshot.DeviceCode] = DateTime.UtcNow;
                }
                // 2026-11-29 20:30 (+07): việc của khung ray camera chuyển sang Services/Rail/RailWorker.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Edge command poll unavailable for {DeviceCode}: {Message}",
                    snapshot.DeviceCode,
                    ex.Message);
            }
        }

    }

    private async Task SyncTelemetryAsync(string backend, CancellationToken ct)
    {
        var pending = await _outbox.PendingAsync(100, ct);
        if (pending.Count == 0)
            return;
        _logger.LogInformation(
            "Telemetry sync: {SnapshotCount} snapshot(s), {ReadingCount} reading(s), pending queue active",
            pending.Count,
            pending.Sum(item => item.Snapshot.Readings.Count));

        var measurements = pending
            .SelectMany(item => item.Snapshot.Readings
            .Where(reading => !string.Equals(reading.Unit, "run", StringComparison.OrdinalIgnoreCase))
            .Select(reading => new
            {
                deviceCode = item.Snapshot.DeviceCode,
                sensorCode = string.IsNullOrWhiteSpace(reading.SensorCode)
                    ? $"float_{reading.Pin}"
                    : reading.SensorCode,
                value = reading.Value,
                unit = string.IsNullOrWhiteSpace(reading.Unit) ? "state" : reading.Unit,
                measuredAt = item.Snapshot.ReceivedAt,
                ipAddress = item.Snapshot.IpAddress,
                eventId = item.EventId
            }))
            .ToList();

        var extras = measurements
            .Where(m => m.sensorCode is "meter_min" or "meter_c")
            .ToList();
        var main = measurements.Except(extras).ToList();
        if (main.Count == 0 && extras.Count == 0)
        {
            foreach (var item in pending)
                await _outbox.RemoveAsync(item.Id, ct);
            return;
        }
        var client = _httpClients.CreateClient();

        using var response = await PostTelemetryAsync(
            client, $"{backend}/api/iot/sensor-data/batch", new { measurements = main }, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Offline telemetry batch failed: {StatusCode}", response.StatusCode);
            return;
        }

        if (extras.Count > 0)
        {
            using var extraResponse = await PostTelemetryAsync(
                client, $"{backend}/api/iot/sensor-data/batch", new { measurements = extras }, ct);
            if (!extraResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("Offline meter batch failed: {StatusCode}", extraResponse.StatusCode);
                return;
            }
        }

        foreach (var item in pending)
            await _outbox.RemoveAsync(item.Id, ct);
        _logger.LogInformation(
            "Telemetry batch accepted by BE; removed {SnapshotCount} snapshot(s) from local queue",
            pending.Count);
    }

    private async Task<bool> ForwardTelemetryAsync(
        string eventId,
        DTOs.TelemetrySnapshot snapshot,
        string backend,
        HttpClient client,
        CancellationToken ct)
    {
        var measurements = snapshot.Readings
            .Where(reading => !string.Equals(reading.Unit, "run", StringComparison.OrdinalIgnoreCase))
            .Select(reading => new
        {
            deviceCode = snapshot.DeviceCode,
            sensorCode = string.IsNullOrWhiteSpace(reading.SensorCode)
                ? $"float_{reading.Pin}"
                : reading.SensorCode,
            value = reading.Value,
            unit = string.IsNullOrWhiteSpace(reading.Unit) ? "state" : reading.Unit,
            measuredAt = snapshot.ReceivedAt,
            ipAddress = snapshot.IpAddress,
            eventId
        }).ToList();

        // meter_min and meter_c are new codes. The live API rejects an unknown
        // code and fails the whole batch, so they go in a second post.
        var extras = measurements
            .Where(m => m.sensorCode is "meter_min" or "meter_c")
            .ToList();
        var main = measurements.Except(extras).ToList();
        if (main.Count == 0 && extras.Count == 0)
            return true;

        using var response = await PostTelemetryAsync(
            client, $"{backend}/api/iot/sensor-data/batch", new { measurements = main }, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "BE telemetry forward failed for {DeviceCode}: {StatusCode}",
                snapshot.DeviceCode,
                response.StatusCode);
            return false;
        }

        if (extras.Count > 0)
        {
            using var extraResponse = await PostTelemetryAsync(
                client, $"{backend}/api/iot/sensor-data/batch", new { measurements = extras }, ct);
            if (!extraResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "BE has no sensor for meter runtime or temperature yet ({StatusCode})",
                    extraResponse.StatusCode);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// POST telemetry kèm X-Edge-Key — BE đóng endpoint nếu thiếu/sai key.
    /// </summary>
    private async Task<HttpResponseMessage> PostTelemetryAsync(
        HttpClient client, string url, object payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            request.Headers.Add("X-Edge-Key", _options.ApiKey);
        return await client.SendAsync(request, ct);
    }

}
