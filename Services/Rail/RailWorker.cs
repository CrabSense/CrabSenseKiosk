using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.Rail;

// 2026-11-29 20:30 (+07): tìm các mạch khung ray đang sống và chạy việc cho từng mạch.
// Chạy riêng với EdgeCommandWorker để một lượt chụp lâu không làm chậm việc gửi số đo.

public sealed class RailWorker : BackgroundService
{
    private static readonly TimeSpan TelemetryFresh = TimeSpan.FromSeconds(30);

    private readonly ITelemetryService _telemetry;
    private readonly IControllerRegistry _controllers;
    private readonly RailRunner _runner;
    private readonly RailOptions _options;
    private readonly ILogger<RailWorker> _logger;
    private readonly Dictionary<string, Task> _running = new(StringComparer.OrdinalIgnoreCase);

    public RailWorker(
        ITelemetryService telemetry,
        IControllerRegistry controllers,
        RailRunner runner,
        IOptions<RailOptions> options,
        ILogger<RailWorker> logger)
    {
        _telemetry = telemetry;
        _controllers = controllers;
        _runner = runner;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var (device, url) in Boards(DateTime.UtcNow))
                {
                    if (_running.TryGetValue(device, out var task) && !task.IsCompleted)
                        continue;
                    _running[device] = RunAsync(device, url, stoppingToken);
                }
                await Task.Delay(Math.Max(200, _options.PollMilliseconds), stoppingToken);
            }
        }
        finally
        {
            await Task.WhenAll(_running.Values);
        }
    }

    private async Task RunAsync(string device, string url, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            await _runner.RunOnceAsync(device, url, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Kiosk đang tắt: dừng khung, việc còn dở sẽ được nhận lại khi chạy lên.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Khung ray {Device}: bỏ lượt hỏi việc này", device);
        }
    }

    /// <summary>
    /// Mạch khai trong cấu hình, cộng mạch đã được duyệt và còn gửi trạng thái động cơ.
    /// </summary>
    internal IReadOnlyList<(string Device, string Url)> Boards(DateTime now)
    {
        var boards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in _telemetry.GetAll())
        {
            if (string.IsNullOrWhiteSpace(snapshot.IpAddress)
                || now - snapshot.ReceivedAt > TelemetryFresh
                || !snapshot.Readings.Any(IsMotor)
                || !_controllers.IsAccepted(snapshot.DeviceCode))
                continue;
            if (BaseUrl(snapshot.IpAddress) is { } url)
                boards.TryAdd(snapshot.DeviceCode, url);
        }
        foreach (var (device, address) in _options.Controllers)
        {
            if (BaseUrl(address) is { } url)
                boards[device] = url;
        }
        return boards
            .Where(board => !_controllers.IsBlocked(board.Key))
            .Select(board => (board.Key, board.Value))
            .ToList();
    }

    private static bool IsMotor(DTOs.TelemetryReadingDto reading)
        => reading.SensorCode is "m1" or "m2" or "m3"
           && string.Equals(reading.Unit, "run", StringComparison.OrdinalIgnoreCase);

    internal static string? BaseUrl(string? address)
    {
        var text = address?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(text))
            return null;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
               && uri.UserInfo.Length == 0
            ? text
            : null;
    }
}
