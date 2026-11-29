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
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{backend}/api/edge/commands/pending" +
                    $"?deviceCode={Uri.EscapeDataString(snapshot.DeviceCode)}");
                request.Headers.Add("X-Edge-Key", _options.ApiKey);
                using var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "BE command poll failed for {DeviceCode}: {StatusCode}",
                        snapshot.DeviceCode,
                        response.StatusCode);
                    continue;
                }

                var envelope = await response.Content
                    .ReadFromJsonAsync<ApiEnvelope<List<EdgeCommand>>>(cancellationToken: ct);
                foreach (var command in envelope?.Data ?? [])
                    await ForwardAsync(snapshot, command, backend, ct);
                await NoteRailJobAsync(snapshot, backend, ct);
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

    private async Task ForwardAsync(
        DTOs.TelemetrySnapshot snapshot,
        EdgeCommand command,
        string backend,
        CancellationToken ct)
    {
        var client = _httpClients.CreateClient();
        var baseUrl = snapshot.IpAddress!.TrimEnd('/');
        if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            baseUrl = $"http://{baseUrl}";

        var delivered = false;
        string? message = null;
        try
        {
            var response = await client.PostAsJsonAsync(
                $"{baseUrl}/api/command",
                new
                {
                    command = command.Command,
                    channel = command.Channel,
                    commandId = command.Id,
                    correlationId = command.CorrelationId
                },
                ct);
            delivered = response.IsSuccessStatusCode;
            message = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            message = ex.Message;
        }

        using var ack = new HttpRequestMessage(
            HttpMethod.Post,
            $"{backend}/api/edge/commands/{command.Id}/ack")
        {
            Content = JsonContent.Create(new
            {
                status = delivered ? "acknowledged" : "failed",
                message
            })
        };
        ack.Headers.Add("X-Edge-Key", _options.ApiKey);
        await client.SendAsync(ack, ct);
        _logger.LogInformation(
            "Command {CommandId} for {DeviceCode}: {Status}",
            command.Id,
            snapshot.DeviceCode,
            delivered ? "acknowledged" : "failed");
    }

    private async Task NoteRailJobAsync(DTOs.TelemetrySnapshot snapshot, string backend, CancellationToken ct)
    {
        try
        {
            var client = _httpClients.CreateClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{backend}/api/rails/jobs?deviceCode={Uri.EscapeDataString(snapshot.DeviceCode)}");
            request.Headers.Add("X-Edge-Key", _options.ApiKey);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return;
            var job = await response.Content.ReadFromJsonAsync<ApiEnvelope<RailJobNote>>(cancellationToken: ct);
            if (job?.Data is null || job.Data.Phase is "unknown" or "stopped")
                return;
            if (job.Data.Kind == "manual" || job.Data.X is null || job.Data.Z is null)
            {
                _logger.LogInformation(
                    "Rail job {Kind} for {DeviceCode} stays off the relay queue.",
                    job.Data.Kind,
                    snapshot.DeviceCode);
                return;
            }
            if (string.IsNullOrWhiteSpace(snapshot.IpAddress))
                return;
            var baseUrl = snapshot.IpAddress.TrimEnd('/');
            if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                baseUrl = $"http://{baseUrl}";
            var posted = false;
            try
            {
                using var board = await client.PostAsJsonAsync(
                    $"{baseUrl}/api/command",
                    new { command = "cap", channel = "1", x = job.Data.X, z = job.Data.Z },
                    ct);
                var text = await board.Content.ReadAsStringAsync(ct);
                posted = board.IsSuccessStatusCode && text.Contains("\"success\":true", StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                posted = false;
            }
            if (posted)
                return;
            using var report = new HttpRequestMessage(
                HttpMethod.Post,
                $"{backend}/api/rails/jobs/report")
            {
                Content = JsonContent.Create(new
                {
                    deviceCode = snapshot.DeviceCode,
                    @event = "fail",
                    boxId = job.Data.BoxId
                })
            };
            report.Headers.Add("X-Edge-Key", _options.ApiKey);
            await client.SendAsync(report, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Rail job poll skipped for {DeviceCode}: {Message}", snapshot.DeviceCode, ex.Message);
        }
    }

    private sealed class RailJobNote
    {
        public string Kind { get; set; } = string.Empty;
        public Guid? BoxId { get; set; }
        public decimal? X { get; set; }
        public decimal? Z { get; set; }
        public string? Phase { get; set; }
    }

    private sealed class ApiEnvelope<T>
    {
        public bool Success { get; set; }
        public T? Data { get; set; }
    }

    private sealed class EdgeCommand
    {
        public Guid Id { get; set; }
        public string Command { get; set; } = string.Empty;
        public string? Channel { get; set; }
        public string? CorrelationId { get; set; }
    }
}
