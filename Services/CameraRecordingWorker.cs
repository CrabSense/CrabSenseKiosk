using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services;

public sealed class CameraRecordingWorker(
    ILogger<CameraRecordingWorker> logger,
    IConfiguration? config = null,
    IHttpClientFactory? factory = null,
    IOptions<EdgeGatewayOptions>? gateway = null,
    KioskMonitoringMetrics? metrics = null) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 2026-12-01 11:20 (+07): cam hộp không ghi mp4. AI lột dùng JPEG khung ray.
        _ = (config, factory, gateway, metrics, stoppingToken);
        logger.LogInformation("Box camera video capture is retired.");
        return Task.CompletedTask;
    }

    internal static bool HasDecodedFrame(string progress) =>
        progress.Split('\n').Any(line => line.StartsWith("frame=", StringComparison.Ordinal)
            && int.TryParse(line.AsSpan(6).Trim(), out var n) && n > 0);
}
