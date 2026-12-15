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
    private readonly RailSpool _spool;
    private readonly RailOptions _options;
    private readonly ILogger<RailWorker> _logger;
    private readonly Dictionary<string, Task> _running = new(StringComparer.OrdinalIgnoreCase);

    public RailWorker(
        ITelemetryService telemetry,
        IControllerRegistry controllers,
        RailRunner runner,
        RailSpool spool,
        IOptions<RailOptions> options,
        ILogger<RailWorker> logger)
    {
        _telemetry = telemetry;
        _controllers = controllers;
        _runner = runner;
        _spool = spool;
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
                var boards = Boards(DateTime.UtcNow);
                foreach (var (device, url) in boards)
                    Start(device, ct => _runner.RunOnceAsync(device, url, ct), stoppingToken);
                // 2026-11-29 23:00 (+07): mạch đang tắt hoặc chưa đăng ký lại sau khi kiosk khởi động
                // lại thì ảnh chờ của nó vẫn được gửi.
                foreach (var device in Waiting(boards))
                    Start(device, ct => _runner.FlushAsync(device, ct), stoppingToken);
                await Task.Delay(Math.Max(200, _options.PollMilliseconds), stoppingToken);
            }
        }
        finally
        {
            await Task.WhenAll(_running.Values);
        }
    }

    /// <summary>Thiết bị còn dữ liệu chờ gửi nhưng không có mạch nào đang sống.</summary>
    internal IReadOnlyList<string> Waiting(IReadOnlyList<(string Device, string Url)> boards)
    {
        var live = boards.Select(board => board.Device).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _spool.Devices().Where(device => !live.Contains(device)).ToList();
    }

    // Mỗi thiết bị chỉ chạy một việc tại một thời điểm.
    private void Start(string device, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        if (_running.TryGetValue(device, out var task) && !task.IsCompleted)
            return;
        _running[device] = RunAsync(device, work, ct);
    }

    private async Task RunAsync(string device, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            await work(ct);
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
                || !_controllers.IsAcceptedSnapshot(snapshot.DeviceCode, snapshot.Mac))
                continue;
            if (BaseUrl(snapshot.IpAddress) is { } url)
                boards.TryAdd(snapshot.DeviceCode, url);
        }
        foreach (var (device, address) in _options.Controllers)
        {
            if (BaseUrl(address) is { } url && !boards.ContainsValue(url))
                boards.TryAdd(device, url);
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
