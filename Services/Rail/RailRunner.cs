using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.Rail;

// 2026-11-29 20:30 (+07): làm trọn một việc của một khung ray: nhận việc, ra lệnh cho mạch,
// chờ mạch dừng, chụp, gửi ảnh và báo kết quả. Mỗi mạch chạy tuần tự từng việc một (BR-78).

public sealed class RailRunner
{
    private static readonly TimeSpan ServerCheck = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SendAgain = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ResendPause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LampWarmUp = TimeSpan.FromMilliseconds(300);

    private readonly IRailBackend _backend;
    private readonly IRailBoard _board;
    private readonly RailSpool _spool;
    private readonly RailOptions _options;
    private readonly ILogger<RailRunner> _logger;
    private readonly Func<DateTime> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private readonly ConcurrentDictionary<string, DateTime> _resendAfter = new(StringComparer.OrdinalIgnoreCase);

    public RailRunner(
        IRailBackend backend,
        IRailBoard board,
        RailSpool spool,
        IOptions<RailOptions> options,
        ILogger<RailRunner> logger)
        : this(backend, board, spool, options.Value, logger, () => DateTime.UtcNow, Task.Delay)
    {
    }

    internal RailRunner(
        IRailBackend backend,
        IRailBoard board,
        RailSpool spool,
        RailOptions options,
        ILogger<RailRunner> logger,
        Func<DateTime> now,
        Func<TimeSpan, CancellationToken, Task> wait)
    {
        _backend = backend;
        _board = board;
        _spool = spool;
        _options = options;
        _logger = logger;
        _now = now;
        _wait = wait;
    }

    private sealed class Run(string device, string url, RailJob job)
    {
        public string Device { get; } = device;
        public string Url { get; } = url;
        public RailJob Job { get; } = job;
        public DateTime? ServerLostSince { get; set; }
        public bool Capture => Job.Kind is "immediate" or "scheduled";
    }

    private sealed record Motion(BoardRail? Arrived, bool Cancelled, string? Reason, bool Fault);

    public async Task RunOnceAsync(string deviceCode, string url, CancellationToken ct)
    {
        var state = await _board.StatusAsync(url, ct);
        // Mạch chưa trả lời thì không nhận việc, để máy chủ hiện khung ray mất kết nối.
        // 2026-11-29 23:00 (+07): ảnh và báo cáo đang chờ vẫn được gửi.
        if (state is null)
        {
            await FlushAsync(deviceCode, ct);
            return;
        }

        // BR-86: đã mất liên lạc giữa chừng thì phải báo xong rồi mới nhận việc mới.
        if (_spool.KeptReport(deviceCode) is { } kept)
        {
            if (await _backend.ReportAsync(kept, ct) == RailSend.Unreachable)
                return;
            _spool.ForgetReport(deviceCode);
            _resendAfter.TryRemove(deviceCode, out _);
        }

        var answer = await _backend.GetJobAsync(deviceCode, ct);
        if (!answer.Reached)
            return;
        var job = answer.Job;
        await ResendPicturesAsync(deviceCode, job?.RunId, ct);

        if (job is null)
        {
            // Việc đã bị hủy trong lúc kiosk không theo dõi: dừng lệnh cũ của kiosk.
            if (state.Moving && state.LastId?.StartsWith("k-", StringComparison.Ordinal) == true)
                await StopAsync(url, ct);
            return;
        }

        var run = new Run(deviceCode, url, job);
        _logger.LogInformation(
            "Khung ray {Device}: việc {Kind} {Box} lần {Attempt}",
            deviceCode, job.Kind, job.BoxCode, job.Attempts + 1);
        switch (job.Kind)
        {
            case "home":
                await HomeAsync(run, ct);
                break;
            case "manual":
                await JogAsync(run, ct);
                break;
            case "immediate":
            case "scheduled":
                await CaptureAsync(run, ct);
                break;
            default:
                await FinishAsync(run, "fail", null, $"Kiosk không hiểu việc \"{job.Kind}\".", ct);
                break;
        }
    }

    // 2026-11-29 23:00 (+07): gửi phần đang chờ trên đĩa mà không cần mạch, ví dụ kiosk vừa khởi động
    // lại trong lúc mạch còn tắt. Không hỏi việc ở đây.
    public async Task FlushAsync(string deviceCode, CancellationToken ct)
    {
        if (Paused(deviceCode))
            return;
        if (_spool.KeptReport(deviceCode) is { } kept)
        {
            if (await _backend.ReportAsync(kept, ct) == RailSend.Unreachable)
            {
                _resendAfter[deviceCode] = _now() + ResendPause;
                return;
            }
            _spool.ForgetReport(deviceCode);
        }
        await ResendPicturesAsync(deviceCode, null, ct);
    }

    private async Task HomeAsync(Run run, CancellationToken ct)
    {
        var motion = await MoveAsync(
            run, new BoardCommand("home", CommandId(run.Job), Speed: run.Job.SpeedMmPerSec), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is { } at)
            await FinishAsync(run, "homed", at, null, ct);
        else
            await FinishAsync(run, motion.Fault ? "fault" : "fail", null, motion.Reason, ct);
    }

    private async Task JogAsync(Run run, CancellationToken ct)
    {
        var job = run.Job;
        if (job.Axis is not ("x" or "z") || job.Distance is not decimal distance)
        {
            await FinishAsync(run, "fail", null, "Lệnh di chuyển tay thiếu trục hoặc quãng đường.", ct);
            return;
        }
        var motion = await MoveAsync(run, new BoardCommand(
            "jog", CommandId(job), Axis: job.Axis, Distance: distance,
            Speed: job.SpeedMmPerSec, MaxX: job.MaxX, MaxZ: job.MaxZ), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is { } at)
            await FinishAsync(run, "moved", at, null, ct);
        else
            await FinishAsync(run, motion.Fault ? "fault" : "fail", null, motion.Reason, ct);
    }

    private async Task CaptureAsync(Run run, CancellationToken ct)
    {
        var job = run.Job;
        if (job.BoxId is not Guid box || job.RunId is not Guid runId
            || job.X is not decimal x || job.Z is not decimal z)
        {
            await FinishAsync(run, "fail", null, "Hộp chưa có điểm dừng hoặc thiếu mã lượt chụp.", ct);
            return;
        }
        var stopped = job.Phase == "stopped";

        // Ảnh của lượt này đã chụp nhưng chưa gửi xong: gửi tiếp, không chụp lại.
        if (_spool.Pending(run.Device).FirstOrDefault(p => p.RunId == runId && p.BoxId == box) is { } saved
            && _spool.Picture(runId) is { } picture)
        {
            await DeliverAsync(run, saved, picture, !stopped, ct);
            return;
        }

        var motion = await MoveAsync(run, new BoardCommand(
            "move", CommandId(job) + (stopped ? "-s" : ""), X: x, Z: z,
            Speed: job.SpeedMmPerSec, MaxX: job.MaxX, MaxZ: job.MaxZ), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is not { } at)
        {
            await FinishAsync(run, motion.Fault ? "fault" : "fail", null, motion.Reason, ct);
            return;
        }

        await _wait(TimeSpan.FromMilliseconds(Math.Clamp(job.SettleMs, 0, 10_000)), ct);

        // BR-77: chỉ chụp sau khi khung đã dừng đúng điểm và đã báo máy chủ.
        if (!stopped)
        {
            var told = await _backend.ReportAsync(
                new RailReport(run.Device, "stopped", box, runId, at.X, at.Z), ct);
            if (told == RailSend.Rejected)
                return;
            if (told == RailSend.Accepted)
                stopped = true;
            else
                run.ServerLostSince ??= _now();
        }

        byte[]? jpeg;
        try
        {
            if (job.UseIrLamp)
            {
                await _board.SendAsync(run.Url, new BoardCommand("lamp", On: 1), ct);
                await _wait(LampWarmUp, ct);
            }
            jpeg = await _board.CaptureAsync(run.Url, ct);
        }
        finally
        {
            if (job.UseIrLamp)
                await _board.SendAsync(run.Url, new BoardCommand("lamp", On: 0), CancellationToken.None);
        }
        if (jpeg is null)
        {
            await FinishAsync(run, "fail", at, "Camera trên mạch không trả được ảnh.", ct);
            return;
        }

        var image = new RailImage(run.Device, box, runId, at.X, at.Z);
        // 2026-11-29 23:00 (+07): chỉ gửi sau khi ảnh đã nằm trên đĩa. Không ghi được thì báo lượt lỗi.
        try
        {
            _spool.Save(image, jpeg);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Khung ray {Device}: không ghi được ảnh xuống đĩa", run.Device);
            await FinishAsync(
                run, "fail", at, "Kiosk không ghi được ảnh xuống đĩa (hết chỗ hoặc thiếu quyền).", ct);
            return;
        }
        await DeliverAsync(run, image, jpeg, !stopped, ct);
    }

    private async Task DeliverAsync(
        Run run, RailImage image, byte[] jpeg, bool tellStopped, CancellationToken ct)
    {
        while (true)
        {
            var result = RailSend.Accepted;
            if (tellStopped)
            {
                result = await _backend.ReportAsync(Stopped(image), ct);
                tellStopped = result == RailSend.Unreachable;
            }
            // 2026-11-29 23:00 (+07): "stopped" bị từ chối (lượt đã đóng) vẫn gửi ảnh, vì máy chủ nhận
            // ảnh bù. Chỉ xóa ảnh khi máy chủ đã nhận; bị từ chối thì giữ lại.
            if (result != RailSend.Unreachable)
                result = await _backend.UploadAsync(image, jpeg, ct);
            if (result == RailSend.Accepted)
            {
                _spool.Remove(image.RunId);
                _logger.LogInformation(
                    "Khung ray {Device}: đã gửi ảnh hộp {Box} ({Bytes} byte)",
                    run.Device, run.Job.BoxCode, jpeg.Length);
                return;
            }
            if (result == RailSend.Rejected)
            {
                _spool.SetAside(image.RunId);
                return;
            }
            if (ServerGone(run))
            {
                KeepLost(run, "Kiosk mất liên lạc với máy chủ khi gửi ảnh. Ảnh được giữ để gửi bù.");
                return;
            }
            await _wait(SendAgain, ct);
        }
    }

    private async Task<Motion> MoveAsync(Run run, BoardCommand command, CancellationToken ct)
    {
        var reply = await _board.SendAsync(run.Url, command, ct);
        if (!reply.Reached)
        {
            // Mạch có thể đã nhận lệnh nhưng trả lời bị rớt.
            await StopAsync(run.Url, ct);
            return Failed("Không gửi được lệnh tới mạch.", false);
        }
        if (!reply.Success)
            return Failed(Explain(reply.Error), run.Capture && reply.Error == "no_origin");

        var started = _now();
        var heard = started;
        var asked = started;
        while (true)
        {
            await _wait(TimeSpan.FromMilliseconds(Math.Max(50, _options.BoardPollMilliseconds)), ct);
            var state = await _board.StatusAsync(run.Url, ct);
            var now = _now();
            if (state is not null)
            {
                heard = now;
                if (state.LastId != command.Id)
                    return Failed("Mạch không còn giữ lệnh này (khởi động lại hoặc có lệnh khác).", true);
                if (!state.Moving)
                {
                    return state.Result switch
                    {
                        "done" => new Motion(state, false, null, false),
                        "stopped" => Failed("Chuyển động bị dừng tại mạch.", false),
                        _ => Failed(Explain(state.Error), true)
                    };
                }
            }
            else if (now - heard >= TimeSpan.FromSeconds(_options.BoardLostSeconds))
            {
                await StopAsync(run.Url, ct);
                return Failed("Mất kết nối với mạch khi đang chạy.", true);
            }
            if (now - started >= TimeSpan.FromSeconds(_options.MoveTimeoutSeconds))
            {
                await StopAsync(run.Url, ct);
                return Failed("Di chuyển quá thời gian cho phép.", true);
            }
            if (now - asked < ServerCheck)
                continue;
            asked = now;
            var answer = await _backend.GetJobAsync(run.Device, ct);
            if (!answer.Reached)
            {
                // BR-86: làm xong hộp hiện tại rồi mới dừng.
                run.ServerLostSince ??= now;
                continue;
            }
            run.ServerLostSince = null;
            if (!SameJob(run.Job, answer.Job))
            {
                _logger.LogInformation("Khung ray {Device}: máy chủ đã hủy hoặc đổi việc, dừng khung.", run.Device);
                await StopAsync(run.Url, ct);
                await TellPositionAsync(run, ct);
                return new Motion(null, true, null, false);
            }
        }
    }

    // 2026-11-29 21:14 (+07): sau khi hủy, chờ khung đứng rồi báo vị trí để máy chủ không giữ vị trí cũ.
    private async Task TellPositionAsync(Run run, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            await _wait(TimeSpan.FromMilliseconds(Math.Max(50, _options.BoardPollMilliseconds)), ct);
            var state = await _board.StatusAsync(run.Url, ct);
            if (state is null || state.Moving)
                continue;
            if (state.Homed)
                await _backend.ReportAsync(
                    new RailReport(run.Device, "position", X: state.X, Z: state.Z), ct);
            return;
        }
    }

    // Báo kết thúc một việc. Máy chủ không trả lời thì thử lại, quá hạn thì giữ lại để báo sau.
    private async Task FinishAsync(Run run, string evt, BoardRail? at, string? reason, CancellationToken ct)
    {
        if (evt is "fail" or "fault")
            _logger.LogWarning("Khung ray {Device}: {Event} - {Reason}", run.Device, evt, reason);
        var report = new RailReport(
            run.Device, evt, run.Job.BoxId, run.Job.RunId, at?.X, at?.Z, reason);
        while (await _backend.ReportAsync(report, ct) == RailSend.Unreachable)
        {
            if (ServerGone(run))
            {
                if (evt == "fault")
                    _spool.KeepReport(report);
                else
                    KeepLost(run, "Kiosk mất liên lạc với máy chủ khi báo kết quả.");
                return;
            }
            await _wait(SendAgain, ct);
        }
    }

    private bool ServerGone(Run run)
    {
        run.ServerLostSince ??= _now();
        return _now() - run.ServerLostSince.Value >= TimeSpan.FromSeconds(_options.LostAfterSeconds);
    }

    private void KeepLost(Run run, string reason)
    {
        _logger.LogWarning("Khung ray {Device}: {Reason}", run.Device, reason);
        _spool.KeepReport(new RailReport(run.Device, "lost", run.Job.BoxId, run.Job.RunId, Reason: reason));
    }

    private async Task ResendPicturesAsync(string deviceCode, Guid? currentRun, CancellationToken ct)
    {
        if (Paused(deviceCode))
            return;
        foreach (var image in _spool.Pending(deviceCode))
        {
            // Ảnh của lượt đang mở được gửi trong phần xử lý lượt đó.
            if (image.RunId == currentRun)
                continue;
            var picture = _spool.Picture(image.RunId);
            var result = picture is null ? RailSend.Rejected : await SendKeptAsync(image, picture, ct);
            switch (result)
            {
                case RailSend.Accepted:
                    _spool.Remove(image.RunId);
                    break;
                case RailSend.Rejected:
                    _spool.SetAside(image.RunId);
                    break;
                default:
                    _spool.Postpone(image.RunId);
                    _resendAfter[deviceCode] = _now() + ResendPause;
                    return;
            }
        }
    }

    private async Task<RailSend> SendKeptAsync(RailImage image, byte[] picture, CancellationToken ct)
    {
        var result = await _backend.UploadAsync(image, picture, ct);
        if (result != RailSend.Rejected)
            return result;
        // Lượt còn mở nhưng máy chủ chưa biết khung đã dừng: báo "stopped" rồi gửi lại.
        var told = await _backend.ReportAsync(Stopped(image), ct);
        return told == RailSend.Accepted ? await _backend.UploadAsync(image, picture, ct) : told;
    }

    private bool Paused(string deviceCode)
        => _resendAfter.TryGetValue(deviceCode, out var after) && _now() < after;

    private static RailReport Stopped(RailImage image)
        => new(image.DeviceCode, "stopped", image.BoxId, image.RunId, image.X, image.Z);

    private Task StopAsync(string url, CancellationToken ct)
        => _board.SendAsync(url, new BoardCommand("stop"), ct);

    private static Motion Failed(string reason, bool fault) => new(null, false, reason, fault);

    private static bool SameJob(RailJob job, RailJob? other)
        => other is not null && other.Kind == job.Kind && other.BoxId == job.BoxId
           && other.RunId == job.RunId && other.Attempts == job.Attempts
           && other.IssuedAt == job.IssuedAt;

    /// <summary>Mạch bỏ qua lệnh trùng mã, nên hỏi lại cùng một việc không làm khung chạy thêm.</summary>
    // 2026-11-29 20:57 (+07): việc về gốc và chạy tay không có mã lượt chụp, dùng mốc phát việc để mạch
    // không coi lệnh mới là lệnh cũ. Mã phải ngắn hơn 48 ký tự.
    internal static string CommandId(RailJob job)
        => job.Kind is "home" or "manual" && job.IssuedAt is long issued
            ? $"k-{issued:x}-{job.Attempts}"
            : $"k-{(job.RunId ?? job.BoxId ?? job.RailId):N}-{job.Attempts}";

    internal static string Explain(string? error) => error switch
    {
        "no_origin" => "Mạch chưa đặt gốc. Đưa cụm camera về góc gốc rồi đặt gốc (lệnh setzero).",
        "limit" => "Điểm đến nằm ngoài giới hạn mà mạch cho phép.",
        "busy" => "Mạch đang chạy lệnh khác.",
        "bad_request" => "Mạch không hiểu lệnh.",
        "wifi" => "Mạch dừng vì mất Wi-Fi.",
        null or "" => "Mạch báo lỗi chuyển động.",
        _ => $"Mạch báo lỗi: {error}"
    };
}
