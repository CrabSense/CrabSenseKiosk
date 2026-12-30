using System.Net.Http.Json;
using System.Text.Json;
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
    private readonly DeviceCredentialCache _deviceCredentials;
    private readonly Dictionary<string, DateTime> _lastForwarded = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastHeartbeat = DateTime.MinValue;
    private long _lastOutboxId;

    private sealed record BatchMeasurement(
        string DeviceCode, string SensorCode, double Value, string Unit,
        DateTime MeasuredAt, string? IpAddress, string EventId,
        [property: JsonIgnore] string OriginalSensorCode)
    {
        [JsonIgnore]
        public TelemetryReceiptKey Key => new(EventId, OriginalSensorCode);
        [JsonIgnore]
        public TelemetryReceiptKey CloudKey => new(EventId, SensorCode);
    }

    private sealed record BatchResult(bool Success, List<MeasurementResult?>? Data);
    private sealed record MeasurementResult(string? EventId, string? SensorCode, bool Success);

    public EdgeCommandWorker(
        ITelemetryService telemetry,
        IHttpClientFactory httpClients,
        IOptions<EdgeGatewayOptions> options,
        IControllerRegistry controllers,
        TelemetryOutbox outbox,
        ILogger<EdgeCommandWorker> logger,
        DeviceCredentialCache deviceCredentials)
    {
        _telemetry = telemetry;
        _httpClients = httpClients;
        _options = options.Value;
        _controllers = controllers;
        _outbox = outbox;
        _logger = logger;
        _deviceCredentials = deviceCredentials;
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

    internal async Task SyncTelemetryAsync(string backend, CancellationToken ct)
    {
        var pending = await _outbox.PendingAsync(100, _lastOutboxId, ct);
        if (pending.Count == 0 && _lastOutboxId != 0)
            pending = await _outbox.PendingAsync(100, ct: ct);
        if (pending.Count == 0)
            return;
        _lastOutboxId = pending[^1].Id;

        _logger.LogInformation(
            "Telemetry sync: {SnapshotCount} snapshot(s), {ReadingCount} reading(s), pending queue active",
            pending.Count,
            pending.Sum(item => item.Readings.Count));

        var measurements = pending
            .SelectMany(item => item.Readings.Select(reading => new BatchMeasurement(
                item.Snapshot.DeviceCode, CloudSensorCode(item.Snapshot.DeviceCode, reading.Key.SensorCode), reading.Reading.Value,
                string.IsNullOrWhiteSpace(reading.Reading.Unit) ? "state" : reading.Reading.Unit,
                item.Snapshot.ReceivedAt, item.Snapshot.IpAddress, reading.Key.EventId,
                reading.Key.SensorCode)));
        // The BE authenticates a single device per batch and rejects unknown sensors before saving any item.
        var batches = measurements.GroupBy(item => (item.DeviceCode, item.SensorCode))
            .SelectMany(group => group.Chunk(1000));
        var confirmed = new HashSet<TelemetryReceiptKey>();
        var client = _httpClients.CreateClient();

        try
        {
            foreach (var batch in batches)
                await SyncTelemetryBatchAsync(client, backend, batch, confirmed, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Offline telemetry connection unavailable: {Message}", ex.Message);
        }

        foreach (var item in pending)
            await _outbox.AcknowledgeAsync(item, confirmed, ct);
        _logger.LogInformation("BE confirmed {ReadingCount} offline reading(s)", confirmed.Count);
    }

    private async Task SyncTelemetryBatchAsync(
        HttpClient client, string backend, BatchMeasurement[] batch,
        HashSet<TelemetryReceiptKey> confirmed, CancellationToken ct)
    {
        // BE stops a batch at its first failed item. Give the remaining items a second pass.
        for (var attempt = 0; attempt < 2 && batch.Length > 0; attempt++)
        {
            using var response = await PostTelemetryAsync(
                client, $"{backend}/api/iot/sensor-data/batch", new { measurements = batch }, batch[0].DeviceCode, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Offline telemetry batch failed for {DeviceCode}/{SensorCode}: {StatusCode}",
                    batch[0].DeviceCode, batch[0].SensorCode, response.StatusCode);
                return;
            }

            BatchResult? result;
            try { result = await response.Content.ReadFromJsonAsync<BatchResult>(cancellationToken: ct); }
            catch (JsonException)
            {
                _logger.LogWarning("BE returned an unreadable offline telemetry receipt");
                return;
            }

            if (result is not { Success: true, Data: { } data })
                return;

            var receipts = data.OfType<MeasurementResult>()
                .Where(receipt => !string.IsNullOrWhiteSpace(receipt.EventId)
                    && !string.IsNullOrWhiteSpace(receipt.SensorCode))
                .ToLookup(receipt => new TelemetryReceiptKey(receipt.EventId!, receipt.SensorCode!));
            foreach (var sample in batch)
            {
                var matching = receipts[sample.CloudKey];
                if (matching.Count() == 1 && matching.Single().Success)
                    confirmed.Add(sample.Key);
            }

            var firstUnconfirmed = Array.FindIndex(batch, sample => !confirmed.Contains(sample.Key));
            if (firstUnconfirmed < 0)
                return;

            _logger.LogWarning("{Count} offline reading(s) still waiting for confirmation for {DeviceCode}/{SensorCode}",
                batch.Count(sample => !confirmed.Contains(sample.Key)), batch[0].DeviceCode, batch[0].SensorCode);
            if (batch.Length != data.Count || batch.Any(sample => receipts[sample.CloudKey].Count() != 1))
                return;
            batch = batch[(firstUnconfirmed + 1)..].Where(sample => !confirmed.Contains(sample.Key)).ToArray();
        }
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
            sensorCode = CloudSensorCode(snapshot.DeviceCode, string.IsNullOrWhiteSpace(reading.SensorCode)
                ? $"float_{reading.Pin}"
                : reading.SensorCode),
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
            client, $"{backend}/api/iot/sensor-data/batch", new { measurements = main }, snapshot.DeviceCode, ct);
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
                client, $"{backend}/api/iot/sensor-data/batch", new { measurements = extras }, snapshot.DeviceCode, ct);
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
        HttpClient client, string url, object payload, string deviceCode, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        var deviceKey = _deviceCredentials.Get(deviceCode);
        if (deviceKey is not null)
            request.Headers.Add("X-Device-Key", deviceKey);
        else if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            request.Headers.Add("X-Edge-Key", _options.ApiKey);
        return await client.SendAsync(request, ct);
    }

    private static string CloudSensorCode(string deviceCode, string sensorCode) =>
        (deviceCode.StartsWith("CrabSense-", StringComparison.OrdinalIgnoreCase)
         || deviceCode.StartsWith("CTRL-", StringComparison.OrdinalIgnoreCase))
        && (sensorCode is "float_1" or "float_2" or "float_3" or "float_4"
            || sensorCode is "meter_v" or "meter_a" or "meter_w" or "meter_va"
                or "meter_kwh" or "meter_hz" or "meter_pf" or "meter_min" or "meter_c")
            ? $"{deviceCode}_{sensorCode}"
            : sensorCode;

}
