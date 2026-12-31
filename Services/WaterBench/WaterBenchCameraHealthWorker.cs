using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed record CameraHealthReport(Guid StationId, string MasterHardwareId, string SlaveHardwareId,
    DateTimeOffset CheckedAt, string Result);
internal sealed record CameraHealthReceipt(string DeviceCode, string State, DateTimeOffset CameraProbedAt, DateTimeOffset? LastSeenAt);

public sealed partial class WaterBenchSession
{
    private object? _cameraHealth;

    private bool CameraIdle()
    {
        if (!_options.EnableCameraHealthSync || !_options.DiagnosticConfigurationValid ||
            !_options.WifiSensorDiagnostics || _options.AutoDispatchSchedule || _options.BackendStationId == Guid.Empty ||
            _wifiSlaveWrite == null || !Identified || _fault || _boot == null || _pending != null || _startPending ||
            _activeBatch != null || _cleanJournal != null || _telemetry == null || NowMs - _telemetryAtMs > 10000)
            return false;
        return !_master!.Value.GetProperty("outputsEnabled").GetBoolean() &&
               !_slave!.Value.GetProperty("outputsEnabled").GetBoolean() &&
               _slave.Value.GetProperty("cameraSupported").GetBoolean() &&
               _telemetry.GetValueOrDefault("armed") == "0" && _telemetry.GetValueOrDefault("local") == "0" &&
               _telemetry.GetValueOrDefault("slave_state") == "0" && _telemetry.GetValueOrDefault("slave_ch") == "0";
    }

    internal async Task<CameraHealthReport?> CheckCameraAsync(CancellationToken ct)
    {
        Task<ReceivedFrame> capture;
        Guid connection;
        lock (_gate)
        {
            // Reserve the same single capture slot as the manual diagnostic. Busy is not a failed frame.
            if (!CameraIdle() || _wifiProbe != null) return null;
            connection = _connection;
            capture = ProbeWifiCameraAsync(ct);
        }
        string result;
        try
        {
            await capture;
            result = "verified";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or FormatException)
        {
            result = "failed";
        }
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (connection != _connection || !CameraIdle()) return null;
            var report = new CameraHealthReport(_options.BackendStationId, _options.MasterHardwareId,
                _options.SlaveHardwareId, DateTimeOffset.UtcNow, result);
            _cameraHealth = new { report.CheckedAt, report.Result, acknowledged = false };
            return report;
        }
    }

    internal void RecordCameraReceipt(CameraHealthReport report, CameraHealthReceipt receipt)
    {
        lock (_gate)
        {
            if (_cameraHealth == null || receipt.DeviceCode != "CAM_WATER_BEND" ||
                Math.Abs((receipt.CameraProbedAt - report.CheckedAt).TotalMilliseconds) > 1) return;
            _cameraHealth = new { report.CheckedAt, report.Result, acknowledged = true,
                receipt.DeviceCode, receipt.State, receipt.LastSeenAt };
        }
    }
}

public sealed class WaterBenchCameraHealthWorker(IHttpClientFactory clients, IOptions<EdgeGatewayOptions> gateway,
    IOptions<WaterBenchOptions> options, WaterBenchSession session, ILogger<WaterBenchCameraHealthWorker> log)
    : BackgroundService
{
    internal static Uri? Endpoint(string root) => BackendSensorDiagnosticWorker.Endpoint(root) is { } endpoint
        ? new Uri(endpoint, "/api/edge/water-bench/camera-status") : null;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var cfg = options.Value;
        var endpoint = Endpoint(gateway.Value.BackendUrl);
        var key = gateway.Value.KioskSecret?.Trim();
        if (!cfg.Enabled || !cfg.EnableCameraHealthSync || !cfg.DiagnosticConfigurationValid || !cfg.WifiSensorDiagnostics ||
            !cfg.EnableSensorDiagnosticSync || cfg.BackendStationId == Guid.Empty || cfg.AutoDispatchSchedule ||
            endpoint == null || string.IsNullOrEmpty(key) || key.Length > 4096 || key.Any(char.IsControl)) return;

        var delay = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromMinutes(1);
            try
            {
                var report = await session.CheckCameraAsync(ct);
                if (report == null) { delay = TimeSpan.FromSeconds(5); continue; }
                using var http = clients.CreateClient("water-bench-camera-health");
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Headers.Add("X-Kiosk-Key", key);
                request.Content = JsonContent.Create(report);
                using var response = await http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    log.LogWarning("Camera status rejected by backend ({Status})", (int)response.StatusCode);
                    continue;
                }
                var receipt = await response.Content.ReadFromJsonAsync<CameraHealthReceipt>(ct);
                if (receipt != null) session.RecordCameraReceipt(report, receipt);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Transport failures must not be reported as a camera failure or stop sensor forwarding.
                log.LogWarning("Camera health check deferred ({Type})", ex.GetType().Name);
            }
        }
    }
}
