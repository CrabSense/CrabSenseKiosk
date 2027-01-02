using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.Rail;

// 2026-11-29 20:30 (+07): làm trọn một việc của một khung ray: nhận việc, ra lệnh cho mạch,
// chờ mạch dừng, chụp, gửi ảnh và báo kết quả. Mỗi mạch chạy tuần tự từng việc một (BR-78).

public sealed class RailRunner
{
    // While the rail is moving, a cancellation must not wait for the normal job polling cycle.
    private static readonly TimeSpan ServerCheck = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan StopCheckTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MovingStatusTimeout = TimeSpan.FromSeconds(1);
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
    private readonly Hdf5ControllerArchive? _archive;
    private readonly ConcurrentDictionary<string, DateTime> _resendAfter = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _rejectedRetryAfter = new(StringComparer.OrdinalIgnoreCase);
    // 2026-11-30 17:06 (+07): mất mạng hoặc lỗi chuyển động thì bắt đặt lại gốc, vì cụm camera có thể đã bị
    // di chuyển bằng tay mà mạch không biết.
    private readonly ConcurrentDictionary<string, Outage> _outages = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _mustForget = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _toldUnhomed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _toldManual = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (bool Enabled, int Open)> _toldLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _toldLimitFault = new(StringComparer.OrdinalIgnoreCase);

    public RailRunner(
        IRailBackend backend,
        IRailBoard board,
        RailSpool spool,
        IOptions<RailOptions> options,
        ILogger<RailRunner> logger,
        Hdf5ControllerArchive? archive = null)
        : this(backend, board, spool, options.Value, logger, () => DateTime.UtcNow, Task.Delay, archive)
    {
    }

    internal RailRunner(
        IRailBackend backend,
        IRailBoard board,
        RailSpool spool,
        RailOptions options,
        ILogger<RailRunner> logger,
        Func<DateTime> now,
        Func<TimeSpan, CancellationToken, Task> wait,
        Hdf5ControllerArchive? archive = null)
    {
        _backend = backend;
        _board = board;
        _spool = spool;
        _options = options;
        _logger = logger;
        _now = now;
        _wait = wait;
        _archive = archive;
    }

    private sealed class Run(string device, string url, RailJob job)
    {
        public string Device { get; } = device;
        public string Url { get; } = url;
        public RailJob Job { get; } = job;
        public DateTime? ServerLostSince { get; set; }
        public bool Capture => Job.Kind is "immediate" or "scheduled" or "makeup";
    }

    private sealed class Outage(DateTime since)
    {
        public DateTime Since { get; } = since;
        public bool Handled { get; set; }
    }

    private sealed record Motion(BoardRail? Arrived, bool Cancelled, string? Reason, bool Fault, BoardRail? FaultState = null);

    public async Task RunOnceAsync(string deviceCode, string url, CancellationToken ct)
    {
        var state = await ObserveStatusAsync(deviceCode, url, ct);
        // Mạch chưa trả lời thì không nhận việc, để máy chủ hiện khung ray mất kết nối.
        // 2026-11-29 23:00 (+07): ảnh và báo cáo đang chờ vẫn được gửi.
        if (state is null)
        {
            Broken(deviceCode);
            await FlushAsync(deviceCode, ct);
            return;
        }

        // 2026-11-30 17:06 (+07): bắt mạch bỏ gốc trước khi báo gì hay nhận việc mới.
        state = await ForgetOriginIfDueAsync(deviceCode, url, state, ct);
        if (state is null)
        {
            await FlushAsync(deviceCode, ct);
            return;
        }

        // BR-86: đã mất liên lạc giữa chừng thì phải báo xong rồi mới nhận việc mới.
        if (_spool.KeptReport(deviceCode) is { } kept)
        {
            var sent = await _backend.ReportAsync(kept, ct);
            if (sent == RailSend.Unreachable)
            {
                Broken(deviceCode);
                return;
            }
            NoteReported(deviceCode, kept.Event, sent);
            _spool.ForgetReport(deviceCode);
            _resendAfter.TryRemove(deviceCode, out _);
        }

        if (!await ReportLimitsAsync(deviceCode, state, ct))
        {
            Broken(deviceCode);
            return;
        }
        if (!state.LimitObserving && state.Error is { } limitError && limitError.StartsWith("limit_", StringComparison.Ordinal)
            && (!_toldLimitFault.TryGetValue(deviceCode, out var toldError) || toldError != limitError))
        {
            var sent = await _backend.ReportAsync(new RailReport(deviceCode, state.Homed ? "limit_stopped" : "fault",
                X: state.X, Z: state.Z, Reason: ExplainBoardFault(state), LimitsEnabled: state.LimitsEnabled, LimitOpen: state.LimitOpen), ct);
            if (sent == RailSend.Unreachable) { Broken(deviceCode); return; }
            if (sent == RailSend.Accepted) _toldLimitFault[deviceCode] = limitError;
        }
        else if (state.Error is null or "")
        {
            _toldLimitFault.TryRemove(deviceCode, out _);
        }

        // 2026-11-30 22:54 (+07): mạch vào hoặc rời chế độ chỉnh tay (lệnh web, lệnh qua cáp, khởi động lại) thì báo máy chủ.
        if (state.Manual != _toldManual.ContainsKey(deviceCode))
        {
            var evt = state.Manual ? "released" : "locked";
            var told = await _backend.ReportAsync(new RailReport(deviceCode, evt), ct);
            if (told == RailSend.Unreachable)
            {
                Broken(deviceCode);
                return;
            }
            if (told == RailSend.Accepted) NoteMode(deviceCode, state.Manual);
        }

        // Retry until the backend accepts the loss of origin.
        if (state.Homed)
            _toldUnhomed.TryRemove(deviceCode, out _);
        else if (!_toldUnhomed.ContainsKey(deviceCode))
        {
            var told = await _backend.ReportAsync(
                new RailReport(deviceCode, "unhomed", Reason: "Mạch mất gốc, cần đặt lại gốc."), ct);
            if (told == RailSend.Unreachable)
            {
                Broken(deviceCode);
                return;
            }
            if (told == RailSend.Accepted) _toldUnhomed[deviceCode] = true;
        }

        if (_outages.ContainsKey(deviceCode) && state.Homed && !state.Moving)
        {
            var synced = await _backend.ReportAsync(
                new RailReport(deviceCode, "position_sync", X: state.X, Z: state.Z), ct);
            if (synced == RailSend.Unreachable) return;
        }

        var answer = await _backend.GetJobAsync(deviceCode, ct, state.Corners);
        if (!answer.Reached)
        {
            Broken(deviceCode);
            return;
        }
        _outages.TryRemove(deviceCode, out _);
        // 2026-12-01 21:56 (+07): bốn góc ghi trên web chuyển xuống controller giữ. Controller không nhận thì lần hỏi sau
        // báo lại góc cũ cho máy chủ.
        if (answer.Corners is { } corners)
            await _board.SendAsync(url, new BoardCommand("corners", Data: corners), ct);
        var job = answer.Job;
        await ResendPicturesAsync(deviceCode, job?.RunId, ct);

        if (job is null)
        {
            // Việc đã bị hủy trong lúc kiosk không theo dõi: dừng lệnh cũ của kiosk.
            if (state.Moving && state.LastId?.StartsWith("k-", StringComparison.Ordinal) == true)
                await StopAsync(url, ct);
            // 2026-11-30 23:02 (+07): khung đang rảnh và có người xem thì chụp một hình gửi lên.
            // Không bật đèn, không lưu xuống đĩa.
            else if (answer.Preview && state.Camera && !state.Moving
                     && await _board.CaptureAsync(url, ct) is { } frame)
                await _backend.PreviewAsync(deviceCode, frame, ct);
            return;
        }

        var run = new Run(deviceCode, url, job);
        _logger.LogInformation(
            "Khung ray {Device}: việc {Kind} {Box} lần {Attempt}",
            deviceCode, job.Kind, job.BoxCode, job.Attempts + 1);
        var ncOffBlocked = state.LimitsEnabled == false
            && !(job.Kind is "manual" or "goto" || job.Kind == "home" && state.Homed);
        if (job.Kind is "home" or "manual" or "goto" or "immediate" or "scheduled" or "makeup"
            && (state.LimitsEnabled is null
                || (state.LimitsEnabled == true
                    && (state.LimitOpen is null || (job.Kind is not ("manual" or "home") && state.LimitOpen != 0
                        && !LeavesOpenLimits(job, state))))
                || ncOffBlocked))
        {
            var reason = state.LimitsEnabled is null || state.LimitOpen is null && !ncOffBlocked
                ? "Chưa đọc được trạng thái bảo vệ công tắc từ ESP."
                : ncOffBlocked
                    ? Explain("limits_disabled")
                    : DescribeOpenLimits(state.LimitOpen.GetValueOrDefault());
            await FinishAsync(run, "fail", state, reason, ct);
            return;
        }
        switch (job.Kind)
        {
            case "home":
                await HomeAsync(run, ct);
                break;
            case "manual":
                await JogAsync(run, state, ct);
                break;
            case "goto":
                await GoToAsync(run, ct);
                break;
            case "setzero":
                await SetZeroAsync(run, ct);
                break;
            case "release":
                await MotorModeAsync(run, true, ct);
                break;
            case "hold":
                await MotorModeAsync(run, false, ct);
                break;
            case "limits_on":
            case "limits_off":
            case "limits_reset":
                await LimitSwitchesAsync(run, ct);
                break;
            case "immediate":
            case "scheduled":
            case "makeup":
                await CaptureAsync(run, ct);
                break;
            default:
                await FinishAsync(run, "fail", null, $"Kiosk không hiểu việc \"{job.Kind}\".", ct);
                break;
        }
    }

    internal static bool LeavesOpenLimits(RailJob job, BoardRail state)
    {
        return job.Kind is "goto" or "scheduled" && state.Homed
            && state.LimitOpen is > 0 and <= 15 && state.LimitOpen is int mask
            && job.X is decimal targetX && job.Z is decimal targetZ
            && ((mask & 1) == 0 || targetX > state.X) && ((mask & 2) == 0 || targetX < state.X)
            && ((mask & 4) == 0 || targetZ > state.Z) && ((mask & 8) == 0 || targetZ < state.Z);
    }

    // 2026-11-29 23:00 (+07): gửi phần đang chờ trên đĩa mà không cần mạch, ví dụ kiosk vừa khởi động
    // lại trong lúc mạch còn tắt. Không hỏi việc ở đây.
    public async Task FlushAsync(string deviceCode, CancellationToken ct)
    {
        if (Paused(deviceCode))
            return;
        if (_spool.KeptReport(deviceCode) is { } kept)
        {
            var sent = await _backend.ReportAsync(kept, ct);
            if (sent == RailSend.Unreachable)
            {
                _resendAfter[deviceCode] = _now() + ResendPause;
                return;
            }
            NoteReported(deviceCode, kept.Event, sent);
            _spool.ForgetReport(deviceCode);
        }
        await ResendPicturesAsync(deviceCode, null, ct);
    }

    private async Task HomeAsync(Run run, CancellationToken ct)
    {
        var motion = await MoveAsync(
            run, new BoardCommand("home", CommandId(run.Job), Percent: run.Job.SpeedPercent), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is { } at)
            await FinishAsync(run, "homed", at, null, ct);
        else
            await FinishAsync(run, motion.Fault ? "fault" : "fail", motion.FaultState, motion.Reason, ct);
    }

    private async Task JogAsync(Run run, BoardRail before, CancellationToken ct)
    {
        var job = run.Job;
        if (job.Axis is not ("x" or "z") || job.Distance is not decimal distance)
        {
            await FinishAsync(run, "fail", null, "Lệnh di chuyển tay thiếu trục hoặc quãng đường.", ct);
            return;
        }
        var commandId = CommandId(job);
        var alreadyAccepted = before.LastId == commandId;
        if (alreadyAccepted && before is { Moving: false, Result: "done" })
        {
            await FinishAsync(run, "moved", before, null, ct);
            return;
        }

        var motion = await MoveAsync(run, new BoardCommand(
            "jog", commandId, Axis: job.Axis, Distance: distance,
            Percent: job.SpeedPercent,
            MaxX: job.MaxX > 0 ? job.MaxX : null,
            MaxZ: job.MaxZ > 0 ? job.MaxZ : null), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is { } at)
        {
            var actual = Math.Abs(job.Axis == "x" ? at.X - before.X : at.Z - before.Z);
            var expected = Math.Abs(distance);
            var tolerance = Math.Max(0.05m, expected * 0.01m);
            if (!alreadyAccepted && Math.Abs(actual - expected) > tolerance)
                await FinishAsync(run, "fault", at,
                    $"ESP báo xong nhưng trục {job.Axis.ToUpperInvariant()} chỉ đổi {actual:0.##} mm; lệnh yêu cầu {expected:0.##} mm. Tọa độ ESP không khớp quãng đường đã yêu cầu.", ct);
            else
                await FinishAsync(run, "moved", at, null, ct);
        }
        else
            await FinishAsync(run, motion.Fault ? "fault" : "fail", motion.FaultState, motion.Reason, ct);
    }

    // 2026-12-01 10:37 (+07): đưa camera tới một điểm. Mạch cho hai trục chạy cùng lúc theo đường thẳng.
    private async Task GoToAsync(Run run, CancellationToken ct)
    {
        var job = run.Job;
        if (job.X is not decimal x || job.Z is not decimal z)
        {
            await FinishAsync(run, "fail", null, "Lệnh đưa camera tới điểm thiếu tọa độ.", ct);
            return;
        }
        var motion = await MoveToTargetAsync(run, new BoardCommand(
            "move", CommandId(job), X: x, Z: z,
            Percent: job.SpeedPercent, MaxX: job.MaxX, MaxZ: job.MaxZ), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is { } at)
            await FinishAsync(run, "moved", at, null, ct);
        else
            await FinishAsync(run, motion.Fault ? "fault" : "fail", motion.FaultState, motion.Reason, ct);
    }

    private async Task<Motion> MoveToTargetAsync(Run run, BoardCommand move, CancellationToken ct)
    {
        var command = move;
        var motion = await MoveAsync(run, command, ct);
        for (var attempt = 1; motion.FaultState is
             { LimitsEnabled: true, Error: "limit_left" or "limit_right" or "limit_bottom" or "limit_top" }; attempt++)
        {
            BoardRail? current;
            var closedOnce = false;
            var nextReport = DateTime.MinValue;
            // Leave the ESP stopped while a switch is open, and still honor Stop or Home from the web.
            while (true)
            {
                var active = await _backend.GetJobAsync(run.Device, ct);
                if (active.Reached && !SameJob(run.Job, active.Job))
                    return new Motion(null, true, null, false);
                if (!active.Reached && ServerGone(run))
                    return motion;
                if (active.Reached)
                    run.ServerLostSince = null;

                current = await ObserveStatusAsync(run.Device, run.Url, ct);
                if (current is { Manual: true } or { Moving: true } or { LimitsEnabled: false }
                    || current is { Homed: true } && current.LastId != command.Id)
                    return motion;
                var ready = active.Reached && current is
                    { LimitsEnabled: true, LimitOpen: 0, Moving: false, LimitObserving: false, Manual: false };
                if (active.Reached && current is not null && (_now() >= nextReport || ready && closedOnce))
                {
                    var resuming = ready && closedOnce;
                    await ReportLimitsAsync(run.Device, current, ct);
                    var sent = await _backend.ReportAsync(new RailReport(
                        run.Device, resuming ? "limit_continue" : "limit_wait",
                        run.Job.BoxId, run.Job.RunId, current.X, current.Z, LimitsEnabled: current.LimitsEnabled,
                        LimitOpen: current.LimitOpen), ct);
                    if (sent == RailSend.Rejected)
                        return motion;
                    if (resuming && sent == RailSend.Accepted)
                        break;
                    nextReport = _now().AddSeconds(5);
                }
                closedOnce = ready;
                await _wait(TimeSpan.FromMilliseconds(Math.Max(50, _options.BoardPollMilliseconds)), ct);
            }

            if (current is not { Homed: true })
            {
                var home = await MoveAsync(run, new BoardCommand(
                    "home", move.Id + $"-h{attempt:x}", Percent: run.Job.SpeedPercent), ct);
                if (home.Cancelled)
                    return home;
                if (home.Arrived is not { Homed: true, X: 0, Z: 0, LimitsEnabled: true } origin
                    || (origin.LimitOpen != 0 && !LeavesOpenLimits(run.Job, origin)))
                    return Failed(home.Reason ?? "Mạch chưa xác nhận về gốc để chạy lại tới điểm.", true);

                var active = await _backend.GetJobAsync(run.Device, ct);
                if (!active.Reached)
                    return Failed("Mất liên lạc với máy chủ sau khi về gốc.", true);
                if (!SameJob(run.Job, active.Job))
                    return new Motion(null, true, null, false);
            }

            command = move with { Id = move.Id + $"-r{attempt:x}" };
            motion = await MoveAsync(run, command, ct);
        }
        return motion;
    }

    // 2026-11-30 17:06 (+07): quản trị hệ thống xác nhận cụm camera đang nằm đúng vạch gốc. Mạch không chạy.
    private async Task SetZeroAsync(Run run, CancellationToken ct)
    {
        var reply = await _board.SendAsync(run.Url, new BoardCommand("setzero"), ct);
        if (!reply.Success)
        {
            var reason = reply.Reached ? Explain(reply.Error) : "Không gửi được lệnh tới mạch.";
            await FinishAsync(run, "fail", null, reason, ct);
            return;
        }
        var state = await ObserveStatusAsync(run.Device, run.Url, ct);
        if (state is not { Homed: true })
        {
            await FinishAsync(run, "fail", null, "Mạch chưa xác nhận đã đặt gốc.", ct);
            return;
        }
        _toldUnhomed.TryRemove(run.Device, out _);
        NoteMode(run.Device, false);
        await FinishAsync(run, "homed", state, null, ct);
    }

    // 2026-11-30 22:54 (+07): bật hoặc tắt chế độ chỉnh tay trên mạch rồi đọc lại để chắc mạch đã đổi.
    private async Task MotorModeAsync(Run run, bool release, CancellationToken ct)
    {
        var reply = await _board.SendAsync(run.Url, new BoardCommand("manual", On: release ? 1 : 0), ct);
        if (!reply.Success)
        {
            var reason = reply.Reached ? Explain(reply.Error) : "Không gửi được lệnh tới mạch.";
            await FinishAsync(run, "fail", null, reason, ct);
            return;
        }
        var state = await ObserveStatusAsync(run.Device, run.Url, ct);
        if (state is null || state.Manual != release)
        {
            await FinishAsync(run, "fail", null, "Mạch chưa xác nhận đã đổi chế độ động cơ.", ct);
            return;
        }
        await FinishAsync(run, release ? "released" : "locked", null, null, ct);
    }

    private async Task LimitSwitchesAsync(Run run, CancellationToken ct)
    {
        var action = run.Job.Kind;
        var requested = action == "limits_on" ? 1 : action == "limits_off" ? 0 : 2;
        var reply = await _board.SendAsync(run.Url, new BoardCommand("limits", On: requested), ct);
        if (!reply.Success)
        {
            var reason = reply.Reached ? Explain(reply.Error) : "Không gửi được lệnh tới mạch.";
            await FinishAsync(run, "fail", null, reason, ct);
            return;
        }
        var state = await ObserveStatusAsync(run.Device, run.Url, ct);
        if (state is null || state.LimitsEnabled != (action != "limits_off")
            || state.LimitOpen is null || (action == "limits_on" && state.LimitOpen != 0)
            || (action == "limits_reset" && !string.IsNullOrEmpty(state.Error)))
        {
            await FinishAsync(run, "fail", state, "ESP chưa xác nhận trạng thái công tắc hành trình.", ct);
            return;
        }
        _toldLimits[run.Device] = (state.LimitsEnabled.Value, state.LimitOpen.Value);
        await FinishAsync(run, "limits_applied", state, null, ct);
    }

    private void NoteMode(string deviceCode, bool manual)
    {
        if (manual)
            _toldManual[deviceCode] = true;
        else
            _toldManual.TryRemove(deviceCode, out _);
    }

    private void Broken(string deviceCode) => _outages.GetOrAdd(deviceCode, _ => new Outage(_now()));

    private void MustForget(string deviceCode) => _mustForget[deviceCode] = true;

    // Máy chủ nhận "lost" hoặc "fault" là đã tự đánh dấu mất gốc, không cần báo thêm.
    private void NoteReported(string deviceCode, string evt, RailSend result)
    {
        if (result == RailSend.Accepted && evt is "lost" or "fault")
            _toldUnhomed[deviceCode] = true;
        if (result == RailSend.Accepted && evt is "released" or "locked")
            NoteMode(deviceCode, evt == "released");
    }

    /// <summary>
    /// Khi có lỗi chuyển động cần bỏ gốc thì gửi "unzero".
    /// Trả null khi mạch chưa bỏ gốc được: chưa nhận việc nào.
    /// </summary>
    private async Task<BoardRail?> ForgetOriginIfDueAsync(
        string deviceCode, string url, BoardRail state, CancellationToken ct)
    {
        if (!_mustForget.ContainsKey(deviceCode))
            return state;
        var reply = await _board.SendAsync(url, new BoardCommand("unzero"), ct);
        if (!reply.Success)
        {
            if (!reply.Reached)
                Broken(deviceCode);
            else
                _logger.LogWarning(
                    "Khung ray {Device}: mạch không nhận lệnh unzero ({Error}), cần nạp bản mới. Chưa nhận việc.",
                    deviceCode, reply.Error);
            return null;
        }
        _mustForget.TryRemove(deviceCode, out _);
        _logger.LogWarning("Khung ray {Device}: đã bắt mạch bỏ gốc, cần đặt lại gốc.", deviceCode);
        return state with { Homed = false };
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

        var before = await ObserveStatusAsync(run.Device, run.Url, ct);
        if (before is { Camera: false })
        {
            await FinishAsync(run, "fail", null, Explain("camera"), ct);
            return;
        }

        var motion = await MoveToTargetAsync(run, new BoardCommand(
            "move", CommandId(job) + (stopped ? "-s" : ""), X: x, Z: z,
            Percent: job.SpeedPercent, MaxX: job.MaxX, MaxZ: job.MaxZ), ct);
        if (motion.Cancelled)
            return;
        if (motion.Arrived is not { } at)
        {
            await FinishAsync(run, motion.Fault ? "fault" : "fail", motion.FaultState, motion.Reason, ct);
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
        DateTime capturedAt;
        try
        {
            if (job.UseIrLamp)
            {
                await _board.SendAsync(run.Url, new BoardCommand("lamp", On: 1), ct);
                await _wait(LampWarmUp, ct);
            }
            capturedAt = _now();
            jpeg = await _board.CaptureAsync(run.Url, ct);
        }
        finally
        {
            if (job.UseIrLamp)
                await _board.SendAsync(run.Url, new BoardCommand("lamp", On: 0), CancellationToken.None);
        }
        if (jpeg is null)
        {
            await FinishAsync(run, "fail", at, Explain("camera"), ct);
            return;
        }

        var image = new RailImage(run.Device, box, runId, at.X, at.Z, capturedAt);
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
        DateTime? boardLostSince = null;
        var asked = started;
        var positionReported = started;
        (decimal X, decimal Z)? lastPosition = null;
        while (true)
        {
            await _wait(TimeSpan.FromMilliseconds(Math.Max(50, _options.BoardPollMilliseconds)), ct);
            var now = _now();
            // Check cancellation before reading board status: a slow status response must not
            // delay sending stop when the server has already cancelled this movement.
            if (now - asked >= ServerCheck)
            {
                asked = now;
                RailJobAnswer answer;
                using (var stopCheck = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    stopCheck.CancelAfter(StopCheckTimeout);
                    try
                    {
                        answer = await _backend.GetJobAsync(run.Device, stopCheck.Token);
                    }
                    catch (OperationCanceledException) when (stopCheck.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        answer = new RailJobAnswer(false, null);
                    }
                }
                if (answer.Reached)
                {
                    run.ServerLostSince = null;
                    if (!SameJob(run.Job, answer.Job))
                    {
                        _logger.LogInformation("Khung ray {Device}: máy chủ đã hủy hoặc đổi việc, dừng khung.", run.Device);
                        await StopAsync(run.Url, ct);
                        await TellPositionAsync(run, ct);
                        return new Motion(null, true, null, false);
                    }
                }
                else
                {
                    // BR-86: mất BE thì hoàn tất hộp hiện tại; không tự coi lỗi mạng là lệnh dừng.
                    run.ServerLostSince ??= now;
                }
            }
            BoardRail? state;
            using (var statusCheck = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                statusCheck.CancelAfter(MovingStatusTimeout);
                try
                {
                    state = await ObserveStatusAsync(run.Device, run.Url, statusCheck.Token);
                }
                catch (OperationCanceledException) when (statusCheck.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    state = null;
                }
            }
            now = _now();
            if (state is not null)
            {
                if (boardLostSince is { } lostAt)
                {
                    started += now - lostAt;
                    boardLostSince = null;
                }
                heard = now;
                if (state.LastId != command.Id)
                    return Failed("Mạch không còn giữ lệnh này (khởi động lại hoặc có lệnh khác).", true);
                if (state.Moving && lastPosition != (state.X, state.Z)
                    && now - positionReported >= TimeSpan.FromSeconds(1))
                {
                    positionReported = now;
                    using var reportTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reportTimeout.CancelAfter(TimeSpan.FromMilliseconds(500));
                    try
                    {
                        var result = await _backend.ReportAsync(
                            new RailReport(run.Device, "position", X: state.X, Z: state.Z), reportTimeout.Token);
                        if (result == RailSend.Accepted)
                            lastPosition = (state.X, state.Z);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Position updates are best-effort; motion monitoring must continue.
                    }
                }
                if (!state.Moving && !state.LimitObserving)
                {
                    return state.Result switch
                    {
                        "done" => new Motion(state, false, null, false),
                        "stopped" => Failed("Chuyển động bị dừng tại mạch.", false),
                        _ => new Motion(null, false, ExplainBoardFault(state), true, state)
                    };
                }
            }
            else if (now - heard >= TimeSpan.FromSeconds(_options.BoardLostSeconds))
            {
                if (boardLostSince is null)
                {
                    boardLostSince = heard;
                    _logger.LogWarning("Khung ray {Device}: mất liên lạc; chờ mạch gửi lại trạng thái.", run.Device);
                }
            }
            if (boardLostSince is null && now - started >= MoveLimit(run.Job, command.Command == "home"))
            {
                await StopAsync(run.Url, ct);
                return Failed("Di chuyển quá thời gian cho phép.", true);
            }
        }
    }

    // 2026-11-30 22:54 (+07): tốc độ rất thấp thì cho thêm thời gian, tính theo hành trình dài nhất ở phần trăm đang đặt
    // (100 % là khoảng 200 mm/s trục ngang, 40 mm/s trục đứng; nhân đôi để dư).
    private TimeSpan MoveLimit(RailJob job, bool homing)
    {
        if (homing) return TimeSpan.FromMinutes(12);
        var percent = Math.Clamp(job.SpeedPercent, 1, 100);
        var slow = 2 * Math.Max((double)job.MaxX / (2.0 * percent), (double)job.MaxZ / (0.4 * percent));
        var normal = (double)_options.MoveTimeoutSeconds;
        return TimeSpan.FromSeconds(slow > 180 ? Math.Max(normal, slow + 60) : normal);
    }

    // 2026-11-29 21:14 (+07): sau khi hủy, chờ khung đứng rồi báo vị trí để máy chủ không giữ vị trí cũ.
    private async Task TellPositionAsync(Run run, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            await _wait(TimeSpan.FromMilliseconds(Math.Max(50, _options.BoardPollMilliseconds)), ct);
            var state = await ObserveStatusAsync(run.Device, run.Url, ct);
            if (state is null || state.Moving)
                continue;
            if (state.Homed)
                await _backend.ReportAsync(
                    new RailReport(run.Device, "position", X: state.X, Z: state.Z), ct);
            return;
        }
    }

    private async Task<bool> ReportLimitsAsync(string device, BoardRail state, CancellationToken ct)
    {
        if (state.LimitsEnabled is not bool enabled || state.LimitOpen is not int open
            || (_toldLimits.TryGetValue(device, out var previous) && previous == (enabled, open)))
            return true;
        var sent = await _backend.ReportAsync(new RailReport(device, "limits",
            LimitsEnabled: enabled, LimitOpen: open), ct);
        if (sent == RailSend.Accepted)
            _toldLimits[device] = (enabled, open);
        return sent != RailSend.Unreachable;
    }

    private async Task<BoardRail?> ObserveStatusAsync(string device, string url, CancellationToken ct)
    {
        var state = await _board.StatusAsync(url, ct);
        _archive?.ObserveRail(device, state, new DateTimeOffset(_now().ToUniversalTime()));
        return state;
    }

    // Báo kết thúc một việc. Máy chủ không trả lời thì thử lại, quá hạn thì giữ lại để báo sau.
    private async Task FinishAsync(Run run, string evt, BoardRail? at, string? reason, CancellationToken ct)
    {
        if (evt == "fault" && at is { Homed: true, Error: "limit_left" or "limit_right" or "limit_bottom" or "limit_top" })
            evt = "limit_stopped";
        if (evt is "fail" or "fault" or "limit_stopped")
        {
            _logger.LogWarning("Khung ray {Device}: {Event} - {Reason}", run.Device, evt, reason);
            _archive?.RecordRailFailure(run.Device, evt, new DateTimeOffset(_now().ToUniversalTime()));
        }
        // 2026-11-30 17:06 (+07): lỗi chuyển động (kẹt, mất mạch giữa đường) thì vị trí không còn đáng tin.
        if (evt == "fault")
            MustForget(run.Device);
        var limitFault = evt is ("fault" or "limit_stopped")
            && at?.Error is ("limit_left" or "limit_right" or "limit_bottom" or "limit_top");
        // The fault report can change the server's mask even when the switches close again
        // before the next poll. Send the next reading regardless of the cached mask.
        if (limitFault)
            _toldLimits.TryRemove(run.Device, out _);
        var report = new RailReport(
            run.Device, evt, run.Job.BoxId, run.Job.RunId, at?.X, at?.Z, reason,
            at?.LimitsEnabled, at?.LimitOpen);
        RailSend sent;
        while ((sent = await _backend.ReportAsync(report, ct)) == RailSend.Unreachable)
        {
            if (ServerGone(run))
            {
                if (evt is "fault" or "limit_stopped")
                    _spool.KeepReport(report);
                else
                    KeepLost(run, "Kiosk mất liên lạc với máy chủ khi báo kết quả.");
                return;
            }
            await _wait(SendAgain, ct);
        }
        NoteReported(run.Device, evt, sent);
        if (evt is ("fault" or "limit_stopped") && sent == RailSend.Accepted
            && at?.Error is { } limitError && limitError.StartsWith("limit_", StringComparison.Ordinal))
            _toldLimitFault[run.Device] = limitError;
    }

    private bool ServerGone(Run run)
    {
        run.ServerLostSince ??= _now();
        return _now() - run.ServerLostSince.Value >= TimeSpan.FromSeconds(_options.LostAfterSeconds);
    }

    private void KeepLost(Run run, string reason)
    {
        _logger.LogWarning("Khung ray {Device}: {Reason}", run.Device, reason);
        MustForget(run.Device);
        _spool.KeepReport(new RailReport(run.Device, "lost", run.Job.BoxId, run.Job.RunId, Reason: reason));
    }

    private async Task ResendPicturesAsync(string deviceCode, Guid? currentRun, CancellationToken ct)
    {
        if (Paused(deviceCode))
            return;
        if (!_rejectedRetryAfter.TryGetValue(deviceCode, out var retryAt) || _now() >= retryAt)
        {
            _spool.RetryRejected();
            _rejectedRetryAfter[deviceCode] = _now().AddMinutes(5);
        }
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
        => job.Kind is "home" or "manual" or "goto" && job.IssuedAt is long issued
            ? $"k-{issued:x}-{job.Attempts}"
            : $"k-{(job.RunId ?? job.BoxId ?? job.RailId):N}-{job.Attempts}";

    private static string DescribeOpenLimits(int open)
    {
        string[] names = ["trái (GPIO33)", "phải (GPIO45)", "dưới (GPIO46)", "trên (GPIO47)"];
        var sides = string.Join(", ", names.Where((_, index) => (open & (1 << index)) != 0));
        return sides.Length > 0
            ? $"Không chạy ray. Công tắc đang báo hở ở biên {sides}."
            : "Chưa đọc được trạng thái công tắc từ ESP.";
    }

    private static string ExplainBoardFault(BoardRail state)
    {
        var message = Explain(state.Error);
        if (state.Error is not ("limit_left" or "limit_right" or "limit_bottom" or "limit_top")
            || state.LimitOpenMs is not int duration || state.LimitOpenCount is not int count || count < 1)
            return message;
        var observation = duration >= 500 && count == 1 ? "Hở liên tục" : "Hở thoáng qua / gián đoạn";
        return $"{message} Trong 500 ms sau khi dừng: {observation}, tổng thời gian hở khoảng {duration} ms, ghi nhận {count} lần.";
    }

    internal static string Explain(string? error) => error switch
    {
        // 2026-11-30 17:06 (+07): nhắc nút trên web.
        "no_origin" => "Mạch chưa đặt gốc. Đưa cụm camera về vạch gốc rồi bấm \"Đặt gốc tại đây\" (hoặc gõ setzero).",
        "limit" => "Điểm đến nằm ngoài giới hạn mà mạch cho phép.",
        "limit_switch" => "ESP chưa xác nhận cả bốn công tắc đã đóng ổn định. Xem trạng thái từng biên trên Web.",
        "limits_disabled" => "Bảo vệ công tắc NC đang tắt. Bật trên Web và kiểm tra cả bốn công tắc trước khi chạy ray.",
        "limit_switch_or_pin_conflict" => "Không bật được bảo vệ: có công tắc đang hở hoặc GPIO bị dùng cho chức năng khác. Kiểm tra bốn chân NC và trạng thái từng biên.",
        "use_home" => "Bốn công tắc đã bật. Dùng Tự tìm gốc thay cho Đặt gốc thủ công.",
        "home_timeout" => "Tự tìm gốc không chạm công tắc trong hành trình đã cấu hình. Kiểm tra hướng chạy, dây và hành trình tối đa.",
        "switch_open" => "Công tắc hành trình đang hở hoặc bị ấn. Xem biên đang hở và kiểm tra công tắc hoặc dây NC.",
        "size_invalid" => "Hành trình đo từ hai công tắc quá ngắn. Kiểm tra vị trí công tắc và hướng động cơ.",
        "limit_left" => "ESP đã dừng xung khi đọc thấy công tắc biên trái (GPIO33) báo hở. Xem trạng thái hiện tại của biên trái trong mục Bảo vệ công tắc hành trình.",
        "limit_right" => "ESP đã dừng xung khi đọc thấy công tắc biên phải (GPIO45) báo hở. Xem trạng thái hiện tại của biên phải trong mục Bảo vệ công tắc hành trình.",
        "limit_bottom" => "ESP đã dừng xung khi đọc thấy công tắc biên dưới (GPIO46) báo hở. Xem trạng thái hiện tại của biên dưới trong mục Bảo vệ công tắc hành trình.",
        "limit_top" => "ESP đã dừng xung khi đọc thấy công tắc biên trên (GPIO47) báo hở. Xem trạng thái hiện tại của biên trên trong mục Bảo vệ công tắc hành trình.",
        "busy" => "Mạch đang chạy lệnh khác.",
        "bad_request" => "Mạch không hiểu lệnh.",
        "manual" => "Mạch đang chỉnh tay. Bấm \"Khóa động cơ\" hoặc \"Đặt gốc tại đây\".",
        "driver" => "TMC2209 không trả lời mạch. Kiểm tra nguồn động cơ và dây UART.",
        "stall" => "Động cơ bị kẹt hoặc chạm cuối hành trình, mạch đã dừng. Gỡ vật cản rồi đặt gốc lại.",
        "pulse" => "Mạch không phát được xung STEP. Kiểm tra timer và chân xung trên board.",
        "noload" => "TMC không thấy tải khi đang chạy. Kiểm tra dây STEP và động cơ.",
        "camera" => "Camera trên mạch không sẵn sàng hoặc không trả được ảnh.",
        "wifi" => "Mạch dừng vì mất Wi-Fi.",
        null or "" => "Mạch báo lỗi chuyển động.",
        _ => $"Mạch báo lỗi: {error}"
    };
}
