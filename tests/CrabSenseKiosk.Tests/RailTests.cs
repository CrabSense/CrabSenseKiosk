using System.Net;
using System.Text.Json;
using CrabSenseKiosk.DTOs;
using CrabSenseKiosk.Services;
using CrabSenseKiosk.Services.Rail;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CrabSenseKiosk.Tests;

// 2026-11-29 20:30 (+07): thử luồng khung ray với máy chủ và mạch giả.
public sealed class RailTests : IDisposable
{
    [Theory]
    [InlineData(5, 119, 124, true)]
    [InlineData(5, 119, 0, false)]
    [InlineData(7, 119, 124, false)]
    [InlineData(2, 119, 124, false)]
    public void Point_move_leaves_open_home_switches_in_the_correct_direction(
        int mask, int targetX, int targetZ, bool allowed)
    {
        var board = new BoardRail("idle", true, 0, 0, null, null, null, true, LimitsEnabled: true, LimitOpen: mask);
        var job = Job("goto") with { X = targetX, Z = targetZ };
        Assert.Equal(allowed, RailRunner.LeavesOpenLimits(job, board));
    }

    private const string Device = "RailCam-AB12";
    private const string Url = "http://192.168.1.50";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "rail-test-" + Guid.NewGuid().ToString("N"));
    private readonly Server _server = new();
    private readonly Board _board = new();
    private readonly RailSpool _spool;
    private readonly RailRunner _runner;
    private DateTime _now = new(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);

    public RailTests()
    {
        _spool = new RailSpool(_folder);
        _runner = NewRunner(_spool);
    }

    private RailRunner NewRunner(RailSpool spool) => new(
        _server, _board, spool,
        new RailOptions { LostAfterSeconds = 20, BoardLostSeconds = 5, MoveTimeoutSeconds = 60 },
        NullLogger<RailRunner>.Instance,
        () => _now,
        (time, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            _now += time;
            return Task.CompletedTask;
        });

    public void Dispose() => Directory.Delete(_folder, true);

    private static RailJob Job(string kind = "scheduled", string? phase = "received", int attempts = 0, bool lamp = false)
        => new(Guid.NewGuid(), kind, kind is "home" or "manual" ? null : Guid.NewGuid(),
            120.5m, 40m, phase, kind == "manual" ? "x" : null, kind == "manual" ? -15m : null,
            Guid.NewGuid(), attempts, 2, 80, 500, lamp, 800m, 600m, "B-01", kind != "home");

    private Task Once() => _runner.RunOnceAsync(Device, Url, default);

    [Theory]
    [InlineData("goto", true)]
    [InlineData("goto", false)]
    [InlineData("scheduled", true)]
    [InlineData("scheduled", false)]
    public async Task Limit_recovery_keeps_the_target_and_homes_only_if_origin_is_lost(string kind, bool homed)
    {
        var job = Job(kind);
        _server.Job = job;
        _board.OpenAfterFirstMoveTrip = 8;
        _board.LoseOriginOnTrip = !homed;
        var pollsWhileOpen = 0;
        _server.OnAsk = _ =>
        {
            if (_board.State.LimitOpen != 8) return;
            Assert.Single(_board.Commands);
            if (++pollsWhileOpen == 3)
                _board.State = _board.State with { LimitOpen = 0 };
        };

        await Once();

        Assert.Equal(homed ? new[] { "move", "move" } : new[] { "move", "home", "move" },
            _board.Commands.Select(command => command.Command));
        Assert.Equal(3, pollsWhileOpen);
        Assert.Equal((job.X, job.Z), (_board.Commands.Last().X, _board.Commands.Last().Z));
        Assert.Equal(_board.Commands.Count, _board.Commands.Select(command => command.Id).Distinct().Count());
        if (kind == "goto")
            Assert.Equal(job.RunId, Assert.Single(_server.Reports.Where(report => report.Event == "moved")).RunId);
        else
        {
            Assert.Equal(job.RunId, Assert.Single(_server.Uploads).RunId);
            Assert.Single(_board.Log.Where(entry => entry == "capture"));
        }
        Assert.DoesNotContain(_server.Reports, report => report.Event is "limit_stopped" or "homed");
    }

    [Fact]
    public async Task Cancelling_while_the_switch_is_open_keeps_the_rail_stopped()
    {
        _server.Job = Job("goto");
        _board.OpenAfterFirstMoveTrip = 8;
        _server.OnAsk = _ =>
        {
            if (_board.State.LimitOpen == 8)
                _server.Job = null;
        };

        await Once();

        Assert.Equal("move", Assert.Single(_board.Commands).Command);
        Assert.DoesNotContain(_server.Reports, report => report.Event == "moved");
    }

    [Fact]
    public async Task Manual_jog_is_allowed_when_nc_is_off_but_automatic_motion_requires_nc_and_closed_switches()
    {
        _board.State = _board.State with { LimitsEnabled = false, LimitOpen = 0 };
        _server.Job = Job("manual");
        await Once();
        Assert.Contains(_board.Commands, command => command.Command == "jog");
        Assert.Contains(_server.Reports, report => report.Event == "moved");

        _server.Reports.Clear();
        _board.Commands.Clear();
        _server.Job = Job("scheduled");
        await Once();
        Assert.Empty(_board.Commands);
        Assert.Contains(_server.Reports, report => report.Event == "fail" && report.Reason!.Contains("NC đang tắt"));

        _server.Reports.Clear();
        _board.State = _board.State with { LimitsEnabled = true, LimitOpen = 2 };
        _server.Job = Job("scheduled");
        await Once();
        Assert.Empty(_board.Commands);
        Assert.Contains(_server.Reports, report => report.Event == "fail" && report.Reason!.Contains("phải (GPIO45)"));
    }

    [Fact]
    public async Task Operator_goto_is_allowed_when_nc_is_off_but_scheduled_motion_is_not()
    {
        _board.State = _board.State with { LimitsEnabled = false, Homed = true };
        _server.Job = Job("goto") with { X = 25m, Z = 10m, BoxId = null };

        await Once();

        Assert.Contains(_board.Commands, command => command.Command == "move");
        Assert.Contains(_server.Reports, report => report.Event == "moved");
    }

    [Fact]
    public async Task Limit_switch_command_waits_for_esp_confirmation_and_reports_failure()
    {
        _board.State = _board.State with { LimitsEnabled = false, LimitOpen = 0 };
        _server.Job = Job("limits_on");
        await Once();
        Assert.Equal(1, Assert.Single(_board.Commands).On);
        Assert.Contains(_server.Reports, report => report.Event == "limits_applied" && report.LimitsEnabled == true);

        _server.Reports.Clear();
        _board.Commands.Clear();
        _board.State = _board.State with { LimitsEnabled = false, LimitOpen = 2 };
        _board.Refuse = "limit_switch_or_pin_conflict";
        await Once();
        Assert.Contains(_server.Reports, report => report.Event == "fail" && report.Reason!.Contains("công tắc đang hở"));
    }

    [Fact]
    public async Task Capture_moves_reports_stop_then_uploads_picture()
    {
        var job = _server.Job = Job(lamp: true);
        _board.ReportMachineCoordinates = true;

        await Once();

        Assert.Equal(new[] { "stopped", "upload" }, _server.Events);
        var move = _board.Commands.First(c => c.Command == "move");
        Assert.Equal((120.5m, 40m, 800m, 600m, 80), (move.X, move.Z, move.MaxX, move.MaxZ, move.Percent));
        Assert.Equal($"k-{job.RunId:N}-0", move.Id);
        Assert.Equal(new[] { "move", "lamp1", "capture", "lamp0" }, _board.Log);
        var upload = Assert.Single(_server.Uploads);
        Assert.Equal((job.BoxId!.Value, job.RunId!.Value, (decimal?)-120.5m), (upload.BoxId, upload.RunId, upload.X));
        Assert.Empty(_spool.Pending(Device));
    }

    [Fact]
    public async Task Makeup_job_uses_the_same_capture_and_durable_upload_path()
    {
        var job = _server.Job = Job("makeup");

        await Once();

        Assert.Equal(new[] { "stopped", "upload" }, _server.Events);
        Assert.Equal(job.BoxId, Assert.Single(_server.Uploads).BoxId);
        Assert.Empty(_spool.Pending(Device));
    }

    // 2026-11-29 20:57 (+07): hai lần chạy tay phải ra hai mã lệnh khác nhau.
    [Fact]
    public void Manual_jobs_issued_apart_get_different_command_ids()
    {
        var first = Job("manual") with { RunId = null, IssuedAt = 1_795_960_000_000 };
        var second = first with { IssuedAt = 1_795_960_005_000 };

        Assert.Equal(RailRunner.CommandId(first), RailRunner.CommandId(first with { }));
        Assert.NotEqual(RailRunner.CommandId(first), RailRunner.CommandId(second));
        Assert.True(RailRunner.CommandId(second).Length < 48);
    }

    [Fact]
    public async Task Stopped_job_captures_without_reporting_stop_again()
    {
        _server.Job = Job(phase: "stopped", attempts: 1);

        await Once();

        Assert.Equal(new[] { "upload" }, _server.Events);
        Assert.EndsWith("-1-s", _board.Commands[0].Id);
    }

    [Fact]
    public async Task Offline_board_takes_no_job()
    {
        _board.Online = false;
        _server.Job = Job();

        await Once();

        Assert.Equal(0, _server.Asked);
    }

    [Fact]
    public async Task Home_reports_homed_with_position()
    {
        _server.Job = Job("home");

        await Once();

        var report = Assert.Single(_server.Reports);
        Assert.Equal(("homed", (decimal?)0m, (decimal?)0m), (report.Event, report.X, report.Z));
    }

    [Fact]
    public async Task Home_without_origin_ends_the_job_with_a_reason()
    {
        _server.Job = Job("home");
        _board.Refuse = "no_origin";

        await Once();

        var report = Assert.Single(_server.Reports);
        Assert.Equal("fail", report.Event);
        Assert.Contains("setzero", report.Reason);
    }

    [Fact]
    public async Task Capture_without_origin_is_a_fault()
    {
        _server.Job = Job();
        _board.Refuse = "no_origin";

        await Once();

        Assert.Equal("fault", Assert.Single(_server.Reports).Event);
    }

    [Fact]
    public async Task Point_outside_limits_fails_the_attempt_only()
    {
        _server.Job = Job();
        _board.Refuse = "limit";

        await Once();

        Assert.Equal("fail", Assert.Single(_server.Reports).Event);
        Assert.Empty(_server.Uploads);
    }

    [Fact]
    public async Task Manual_move_sends_relative_distance_and_reports_moved()
    {
        _server.Job = Job("manual");

        await Once();

        var jog = _board.Commands[0];
        Assert.Equal(("jog", "x", (decimal?)-15m), (jog.Command, jog.Axis, jog.Distance));
        Assert.Equal(800m, jog.MaxX);
        Assert.Equal(600m, jog.MaxZ);
        Assert.Equal("moved", Assert.Single(_server.Reports).Event);
    }

    [Fact]
    public async Task Manual_jog_reports_existing_completion_when_the_same_job_is_delivered_again()
    {
        var job = Job("manual");
        _server.Job = job;
        _board.State = _board.State with { X = -15, LastId = RailRunner.CommandId(job), Result = "done" };

        await Once();

        Assert.Empty(_board.Commands);
        var report = Assert.Single(_server.Reports);
        Assert.Equal("moved", report.Event);
        Assert.Equal(-15m, report.X);
    }

    [Fact]
    public async Task Manual_jog_reports_fault_when_board_says_done_without_position_change()
    {
        _server.Job = Job("manual");
        _board.CompleteWithoutMoving = true;

        await Once();

        var report = Assert.Single(_server.Reports, item => item.Event == "fault");
        Assert.Contains("ESP báo xong nhưng trục X chỉ đổi 0 mm", report.Reason);
    }

    // 2026-12-01 10:37 (+07): đưa camera tới điểm gửi một lệnh "move" cho cả hai trục.
    [Fact]
    public async Task Go_to_point_sends_one_move_for_both_axes_and_reports_moved()
    {
        _server.Job = Job("goto") with { BoxId = null, X = 120m, Z = 45m, IssuedAt = 1_795_960_000_000 };

        await Once();

        var move = _board.Commands[0];
        Assert.Equal(("move", (decimal?)120m, (decimal?)45m), (move.Command, move.X, move.Z));
        Assert.StartsWith("k-", move.Id);
        Assert.True(move.Id!.Length < 48);
        Assert.Equal("moved", Assert.Single(_server.Reports).Event);
        Assert.Empty(_server.Uploads);
    }

    [Fact]
    public async Task Go_to_point_without_coordinates_fails_without_moving()
    {
        _server.Job = Job("goto") with { BoxId = null, X = null, Z = null };

        await Once();

        Assert.Equal("fail", Assert.Single(_server.Reports).Event);
        Assert.Empty(_board.Log);
    }

    // 2026-12-01 21:56 (+07): bốn góc đi từ controller lên máy chủ và từ web xuống controller.
    [Fact]
    public async Task Corners_are_reported_when_idle_and_new_ones_go_to_the_board()
    {
        _board.State = new BoardRail("idle", true, 0, 0, null, null, null, true, Corners: ";;;");
        _server.NewCorners = "0,0;;;";

        await Once();

        Assert.Equal(";;;", Assert.Single(_server.HeldCorners));
        var sent = Assert.Single(_board.Commands);
        Assert.Equal(("corners", "0,0;;;"), (sent.Command, sent.Data));
    }

    // 2026-11-30 17:06 (+07): đặt gốc, báo mất gốc và bắt đặt lại gốc sau mất mạng hoặc lỗi.
    [Fact]
    public async Task Set_zero_job_marks_the_current_position_and_reports_homed()
    {
        _board.State = new BoardRail("idle", false, 37, 12, null, null, null, true);
        _server.Job = Job("setzero") with { BoxId = null };

        await Once();

        Assert.Equal(new[] { "unhomed", "homed" }, _server.Events);
        Assert.Equal(new[] { "setzero" }, _board.Log);
        var homed = _server.Reports[^1];
        Assert.Equal(((decimal?)0m, (decimal?)0m), (homed.X, homed.Z));
    }

    [Fact]
    public async Task Refused_set_zero_fails_with_a_reason()
    {
        _server.Job = Job("setzero") with { BoxId = null };
        _board.Refuse = "busy";

        await Once();

        var report = Assert.Single(_server.Reports);
        Assert.Equal("fail", report.Event);
        Assert.False(string.IsNullOrWhiteSpace(report.Reason));
    }

    [Fact]
    public async Task Lost_origin_is_reported_once_each_time()
    {
        _board.State = new BoardRail("idle", false, 0, 0, null, null, null, true);
        await Once();
        await Once();
        Assert.Equal(new[] { "unhomed" }, _server.Events);

        _board.State = _board.State with { Homed = true };
        await Once();
        _board.State = _board.State with { Homed = false };
        await Once();

        Assert.Equal(new[] { "unhomed", "unhomed" }, _server.Events);
    }

    [Fact]
    public async Task Limit_trip_reaches_backend_once_with_the_open_switch()
    {
        _board.State = new BoardRail("idle", false, 0, 0, null, "error", "limit_right", true,
            LimitsEnabled: true, LimitOpen: 2);

        await Once();
        await Once();

        Assert.Single(_server.LimitReports, report => report.LimitOpen == 2);
        Assert.Single(_server.Reports, report => report.Event == "fault"
            && report.LimitOpen == 2 && report.Reason!.Contains("biên phải"));
    }

    // 2026-11-30 22:56 (+07): chế độ chỉnh tay (nhả, khóa động cơ) và tốc độ theo phần trăm.
    [Fact]
    public async Task Release_job_releases_the_motors_and_reports_released_once()
    {
        _server.Job = Job("release") with { BoxId = null, RunId = null };

        await Once();
        _server.Job = null;
        await Once();
        await Once();

        var command = Assert.Single(_board.Commands);
        Assert.Equal(("manual", (int?)1), (command.Command, command.On));
        Assert.Equal(new[] { "released", "unhomed" }, _server.Events);
    }

    [Fact]
    public async Task Hold_job_locks_the_motors_and_reports_locked_once()
    {
        _board.State = new BoardRail("idle", false, 0, 0, null, null, null, true, Manual: true);
        await Once();
        _server.Job = Job("hold") with { BoxId = null, RunId = null };

        await Once();
        _server.Job = null;
        await Once();

        var command = Assert.Single(_board.Commands);
        Assert.Equal(("manual", (int?)0), (command.Command, command.On));
        Assert.Equal(new[] { "released", "unhomed", "locked" }, _server.Events);
    }

    [Fact]
    public async Task Hand_mode_changed_on_the_board_is_told_to_the_server()
    {
        await Once();
        _board.State = _board.State with { Manual = true, Homed = false };
        await Once();
        await Once();
        _board.State = _board.State with { Manual = false };
        await Once();
        await Once();

        Assert.Equal(new[] { "released", "unhomed", "locked" }, _server.Events);
        Assert.Empty(_board.Commands);
    }

    [Fact]
    public async Task Refused_release_fails_with_a_reason()
    {
        _server.Job = Job("release") with { BoxId = null, RunId = null };
        _board.Refuse = "bad_request";

        await Once();

        var report = Assert.Single(_server.Reports);
        Assert.Equal("fail", report.Event);
        Assert.False(string.IsNullOrWhiteSpace(report.Reason));
    }

    [Fact]
    public async Task Slow_speed_is_given_more_time_to_arrive()
    {
        _server.Job = Job() with { SpeedPercent = 1 };
        _board.MovingFor = 1000;

        await Once();

        Assert.Contains(_server.Reports, report => report.Event == "position" && report.X == 1 && report.Z == 1);
        Assert.Equal(new[] { "stopped", "upload" }, _server.Events.Where(item => item != "position"));
    }

    [Fact]
    public async Task Moving_rail_reports_changing_positions_before_arrival()
    {
        _server.Job = Job() with { SpeedPercent = 1 };
        _board.MovingFor = 30;
        _board.ProgressWhileMoving = true;

        await Once();

        var positions = _server.Reports.Where(report => report.Event == "position").ToArray();
        Assert.True(positions.Length >= 2);
        Assert.True(positions[^1].X > positions[0].X);
        Assert.True(positions[^1].Z > positions[0].Z);
        Assert.Equal(new[] { "stopped", "upload" }, _server.Events.Where(item => item != "position"));
    }

    // 2026-11-30 23:02 (+07): hình xem trực tiếp.
    [Fact]
    public async Task Idle_rail_sends_a_picture_only_while_someone_is_watching()
    {
        await Once();
        Assert.Empty(_server.Previews);
        _server.Preview = true;
        await Once();

        Assert.Equal(Board.Jpeg, Assert.Single(_server.Previews));
        Assert.Empty(_server.Events);
        Assert.Empty(_server.Uploads);
        Assert.Empty(_spool.Pending(Device));
        Assert.DoesNotContain("lamp1", _board.Log);
    }

    [Fact]
    public async Task No_preview_picture_while_a_job_runs_or_without_a_camera()
    {
        _server.Preview = true;
        _board.State = _board.State with { Camera = false };
        await Once();
        _board.State = _board.State with { Camera = true };
        _server.Job = Job("manual");
        await Once();

        Assert.Empty(_server.Previews);
    }

    [Fact]
    public async Task Short_server_outage_keeps_the_origin()
    {
        _server.Down = true;
        await Once();
        _now += TimeSpan.FromSeconds(10);
        _server.Down = false;
        await Once();
        _now += TimeSpan.FromSeconds(30);
        await Once();

        Assert.DoesNotContain("unzero", _board.Log);
        Assert.Equal(new[] { "position_sync" }, _server.Events);
        Assert.Contains(_server.Reports, report => report.Event == "position_sync" && report.X == 0 && report.Z == 0);
    }

    [Fact]
    public async Task Long_idle_server_outage_keeps_the_origin()
    {
        _server.Down = true;
        await Once();
        _now += TimeSpan.FromSeconds(25);
        await Once();
        await Once();
        _server.Down = false;
        await Once();

        Assert.DoesNotContain("unzero", _board.Log);
        Assert.DoesNotContain("unhomed", _server.Events);
    }

    [Fact]
    public async Task Board_back_after_a_long_silence_keeps_the_origin()
    {
        _board.Online = false;
        await Once();
        _now += TimeSpan.FromSeconds(25);
        _board.Online = true;

        await Once();

        Assert.DoesNotContain("unzero", _board.Log);
        Assert.DoesNotContain("unhomed", _server.Events);
    }

    [Fact]
    public async Task Motion_fault_forgets_the_origin_on_the_next_poll()
    {
        _server.Job = Job();
        _board.Forgets = true;
        await Once();
        _server.Job = null;
        _board.Forgets = false;

        await Once();

        Assert.Contains("unzero", _board.Log);
        Assert.Equal(new[] { "fault" }, _server.Events);
    }

    [Fact]
    public async Task Board_that_cannot_forget_the_origin_takes_no_job()
    {
        _server.Job = Job();
        _board.Forgets = true;
        await Once();
        _board.RefuseUnzero = true;
        var asked = _server.Asked;

        await Once();

        Assert.Equal(asked, _server.Asked);
    }

    [Fact]
    public async Task Missing_picture_fails_the_attempt()
    {
        _server.Job = Job();
        _board.Picture = null;

        await Once();

        Assert.Equal(new[] { "stopped", "fail" }, _server.Events);
    }

    [Fact]
    // 2026-11-29 21:14 (+07): hủy việc thì chỉ báo vị trí khung đã dừng.
    public async Task Cancelled_job_stops_the_board_and_reports_only_the_position()
    {
        _server.Job = Job();
        _board.MovingFor = 100;
        DateTime? stoppedAt = null;
        _board.OnCommand = command =>
        {
            if (command == "stop") stoppedAt = _now;
        };
        var startedAt = _now;
        _server.OnAsk = count =>
        {
            if (count > 1)
                _server.Job = null;
        };

        await Once();

        Assert.Contains("stop", _board.Log);
        Assert.True(stoppedAt - startedAt < TimeSpan.FromSeconds(1),
            $"Stop took {stoppedAt - startedAt}; the moving rail must check cancellation promptly.");
        Assert.Equal("position", Assert.Single(_server.Reports).Event);
        Assert.Empty(_server.Uploads);
    }

    [Fact]
    public async Task Board_that_forgets_the_command_is_a_fault()
    {
        _server.Job = Job();
        _board.Forgets = true;

        await Once();

        Assert.Equal("fault", Assert.Single(_server.Reports).Event);
    }

    [Fact]
    public async Task Board_reconnects_during_motion_and_reports_final_position()
    {
        _server.Job = Job("manual");
        _board.SilentReadsAfterCommand = 30;

        await Once();

        Assert.Contains(_server.Reports, report => report.Event == "moved" && report.X == -15m);
        Assert.DoesNotContain("stop", _board.Log);
    }

    [Fact]
    public async Task Motion_that_never_ends_times_out()
    {
        _server.Job = Job();
        _board.MovingFor = int.MaxValue;

        await Once();

        Assert.Contains(_server.Reports, report => report.Event == "position");
        Assert.Equal("fault", Assert.Single(_server.Reports, report => report.Event == "fault").Event);
        Assert.Contains("stop", _board.Log);
    }

    [Fact]
    public async Task Short_outage_retries_and_sends_in_order()
    {
        _server.Job = Job();
        _server.DownForSends = 3;

        await Once();

        Assert.Equal(new[] { "stopped", "upload" }, _server.Events);
        Assert.Null(_spool.KeptReport(Device));
        Assert.Empty(_spool.Pending(Device));
    }

    [Fact]
    public async Task Long_outage_keeps_picture_then_reports_lost_before_sending_it()
    {
        var job = _server.Job = Job();
        _server.Down = true;
        _server.StayReachableForJobs = true;

        await Once();

        Assert.Empty(_server.Events);
        Assert.Equal(job.RunId, Assert.Single(_spool.Pending(Device)).RunId);
        Assert.Equal("lost", _spool.KeptReport(Device)!.Event);
        Assert.DoesNotContain("unzero", _board.Log);

        // Còn mất liên lạc thì không nhận việc mới.
        var asked = _server.Asked;
        await Once();
        Assert.Equal(asked, _server.Asked);
        // 2026-11-30 17:06 (+07): mất máy chủ thì mạch bị bắt bỏ gốc ngay cả khi chưa có mạng lại.
        Assert.Contains("unzero", _board.Log);

        _server.Down = false;
        _server.Job = null;
        await Once();

        Assert.Equal(new[] { "lost", "position_sync", "upload" }, _server.Events);
        Assert.Empty(_spool.Pending(Device));
        Assert.Null(_spool.KeptReport(Device));
    }

    [Fact]
    public async Task Kept_picture_of_the_open_run_is_sent_instead_of_taking_a_new_one()
    {
        var job = _server.Job = Job(phase: "received");
        _spool.Save(new RailImage(Device, job.BoxId!.Value, job.RunId!.Value, 120.5m, 40m), Board.Jpeg);

        await Once();

        Assert.Equal(new[] { "stopped", "upload" }, _server.Events);
        Assert.Empty(_board.Commands);
        Assert.Empty(_spool.Pending(Device));
    }

    // 2026-11-29 23:00 (+07): ảnh chưa gửi được không bao giờ bị tự xóa, kể cả khi khởi động lại.
    [Fact]
    public async Task Refused_old_picture_is_kept_aside_and_tried_again_after_restart()
    {
        var image = Waiting();
        _server.UploadAnswer = RailSend.Rejected;
        _server.ReportAnswer = _ => RailSend.Rejected;

        await Once();

        Assert.Empty(_spool.Pending(Device));
        var kept = Path.Combine(_folder, "rejected", $"img-{image.RunId:N}.jpg");
        Assert.Equal(Board.Jpeg, File.ReadAllBytes(kept));

        var restarted = new RailSpool(_folder);

        Assert.Equal(image, Assert.Single(restarted.Pending(Device)));
        Assert.Equal(Board.Jpeg, restarted.Picture(image.RunId));
    }

    [Fact]
    public async Task Picture_stays_on_disk_while_the_server_cannot_take_it()
    {
        var image = Waiting();
        _server.UploadAnswer = RailSend.Unreachable;

        for (var i = 0; i < 5; i++)
        {
            await Once();
            _now += TimeSpan.FromMinutes(1);
        }

        Assert.Equal(5, _server.Uploads.Count);
        Assert.Equal(image, Assert.Single(new RailSpool(_folder).Pending(Device)));
    }

    [Fact]
    public async Task Picture_that_keeps_failing_does_not_block_the_next_one()
    {
        var first = Waiting();
        File.SetLastWriteTimeUtc(
            Path.Combine(_folder, $"img-{first.RunId:N}.json"), DateTime.UtcNow.AddMinutes(-5));
        var second = Waiting();
        _server.UploadAnswerFor = image => image.RunId == first.RunId ? RailSend.Unreachable : RailSend.Accepted;

        await Once();
        _now += TimeSpan.FromMinutes(1);
        await Once();

        Assert.Equal(first, Assert.Single(_spool.Pending(Device)));
        Assert.Contains(second, _server.Uploads);
    }

    [Fact]
    public async Task Kiosk_closed_while_sending_sends_the_same_picture_after_restart()
    {
        var job = _server.Job = Job();
        _server.UploadAnswer = RailSend.Unreachable;
        using var shutdown = new CancellationTokenSource();
        _server.OnUpload = shutdown.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewRunner(_spool).RunOnceAsync(Device, Url, shutdown.Token));

        _server.OnUpload = null;
        _server.UploadAnswer = RailSend.Accepted;
        _server.Job = job with { Phase = "stopped" };
        _server.Events.Clear();
        _board.Log.Clear();
        var restarted = new RailSpool(_folder);

        await NewRunner(restarted).RunOnceAsync(Device, Url, default);

        Assert.Equal(new[] { "upload" }, _server.Events);
        Assert.DoesNotContain("capture", _board.Log);
        Assert.Empty(restarted.Pending(Device));
    }

    [Fact]
    public async Task Waiting_picture_is_sent_while_the_board_is_off()
    {
        var image = Waiting();
        _board.Online = false;
        _server.Job = Job();

        await Once();

        Assert.Equal(image, Assert.Single(_server.Uploads));
        Assert.Equal(0, _server.Asked);
        Assert.Empty(_spool.Pending(Device));
    }

    [Fact]
    public async Task Open_run_picture_reports_the_stop_first_when_the_server_asks_for_it()
    {
        Waiting();
        _board.Online = false;
        var told = false;
        _server.ReportAnswer = _ =>
        {
            told = true;
            return RailSend.Accepted;
        };
        _server.UploadAnswerFor = _ => told ? RailSend.Accepted : RailSend.Rejected;

        await Once();

        Assert.Equal(new[] { "upload", "stopped", "upload" }, _server.Events);
        Assert.Empty(_spool.Pending(Device));
        Assert.False(Directory.Exists(Path.Combine(_folder, "rejected")));
    }

    [Fact]
    public async Task Picture_is_still_sent_when_the_run_was_closed_before_the_stop_report()
    {
        var job = _server.Job = Job(phase: "received");
        _spool.Save(new RailImage(Device, job.BoxId!.Value, job.RunId!.Value, 1m, 1m), Board.Jpeg);
        _server.ReportAnswer = _ => RailSend.Rejected;

        await Once();

        Assert.Equal(new[] { "stopped", "upload" }, _server.Events);
        Assert.Empty(_spool.Pending(Device));
    }

    [Fact]
    public async Task Disk_that_cannot_take_the_picture_fails_the_attempt_without_uploading()
    {
        var job = _server.Job = Job();
        Directory.CreateDirectory(Path.Combine(_folder, $"img-{job.RunId!.Value:N}.jpg.tmp"));

        await Once();

        Assert.Empty(_server.Uploads);
        Assert.Equal("fail", _server.Reports[^1].Event);
    }

    [Fact]
    public void Half_written_files_are_recovered_only_when_complete()
    {
        var good = new RailImage(Device, Guid.NewGuid(), Guid.NewGuid(), 1m, 2m);
        var broken = new RailImage(Device, Guid.NewGuid(), Guid.NewGuid(), 1m, 2m);
        _spool.Save(good, Board.Jpeg);
        _spool.Save(broken, Board.Jpeg);
        // Giả lập tắt ngang: chưa kịp đổi tên tệp tạm.
        foreach (var run in new[] { good.RunId, broken.RunId })
        foreach (var extension in new[] { "jpg", "json" })
        {
            var path = Path.Combine(_folder, $"img-{run:N}.{extension}");
            File.Move(path, path + ".tmp");
        }
        File.WriteAllBytes(Path.Combine(_folder, $"img-{broken.RunId:N}.jpg.tmp"), [0xFF, 0xD8, 0xFF, 1]);
        File.WriteAllBytes(Path.Combine(_folder, $"img-{broken.RunId:N}.json.tmp"), "{\"dev"u8.ToArray());

        var restarted = new RailSpool(_folder);

        Assert.Equal(good, Assert.Single(restarted.Pending(Device)));
        Assert.Equal(Board.Jpeg, restarted.Picture(good.RunId));
        Assert.Null(restarted.Picture(broken.RunId));
    }

    [Fact]
    public void Restart_recovers_capture_time_and_box_before_manifest_rename()
    {
        var image = new RailImage(Device, Guid.NewGuid(), Guid.NewGuid(), 1m, 2m, DateTime.UtcNow);
        _spool.Save(image, Board.Jpeg);
        var path = Path.Combine(_folder, $"img-{image.RunId:N}.json");
        File.Move(path, path + ".pending");
        var restarted = new RailSpool(_folder);
        Assert.Equal(image, Assert.Single(restarted.Pending(Device)));
        Assert.Equal(Board.Jpeg, restarted.Picture(image.RunId));
    }

    [Fact]
    public void Many_waiting_pictures_are_all_kept()
    {
        for (var i = 0; i < 520; i++)
            Waiting();

        Assert.Equal(520, _spool.Pending(Device).Count);
    }

    [Fact]
    public void Worker_flushes_devices_that_have_waiting_data_but_no_live_board()
    {
        Waiting();
        _spool.KeepReport(new RailReport("Rail-Other", "lost"));
        var worker = new RailWorker(new TelemetryService(), new ControllerRegistry(), _runner, _spool,
            Options.Create(new RailOptions()), NullLogger<RailWorker>.Instance);

        Assert.Equal(new[] { "Rail-Other", Device }, worker.Waiting([]).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "Rail-Other" }, worker.Waiting([(Device, Url)]));
    }

    private RailImage Waiting()
    {
        var image = new RailImage(Device, Guid.NewGuid(), Guid.NewGuid(), 1m, 1m);
        _spool.Save(image, Board.Jpeg);
        return image;
    }

    [Fact]
    public async Task Idle_server_stops_a_leftover_kiosk_command_only()
    {
        _board.State = new BoardRail("moving", true, 1, 1, "serial", null, null, true);
        await Once();
        Assert.DoesNotContain("stop", _board.Log);

        _board.State = new BoardRail("moving", true, 1, 1, "k-abc-0", null, null, true);
        await Once();
        Assert.Contains("stop", _board.Log);
    }

    [Fact]
    public void Worker_picks_live_approved_rail_boards_and_configured_ones()
    {
        var telemetry = new TelemetryService();
        var registry = new ControllerRegistry();
        void Send(string code, string unit, string sensor) => telemetry.Store(new TelemetryPayload
        {
            DeviceCode = code, Mac = code, IpAddress = "192.168.1.9",
            Readings = [new TelemetryReadingDto { Pin = 1, SensorCode = sensor, Unit = unit }]
        });
        Send("Rail-Ok", "run", "m1");
        Send("Rail-Pending", "run", "m1");
        Send("Sensor", "C", "temp");
        Send("Rail-Blocked", "run", "m1");
        registry.Set("Rail-Ok", "Approved");
        registry.Set("Sensor", "Approved");
        registry.Set("Rail-Blocked", "Revoked");
        var options = new RailOptions
        {
            Controllers = new() { ["Rail-Fixed"] = "192.168.1.77", ["Rail-Blocked"] = "192.168.1.78" }
        };
        var worker = new RailWorker(telemetry, registry, _runner, _spool, Options.Create(options),
            NullLogger<RailWorker>.Instance);

        var boards = worker.Boards(DateTime.UtcNow).OrderBy(b => b.Device).ToList();

        Assert.Equal(new[] { ("Rail-Fixed", "http://192.168.1.77"), ("Rail-Ok", "http://192.168.1.9") }, boards);
        Assert.Single(worker.Boards(DateTime.UtcNow.AddMinutes(5)));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, RailSend.Accepted)]
    [InlineData(HttpStatusCode.Conflict, RailSend.Rejected)]
    [InlineData(HttpStatusCode.BadRequest, RailSend.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, RailSend.Unreachable)]
    [InlineData(HttpStatusCode.InternalServerError, RailSend.Unreachable)]
    public async Task Backend_upload_uses_edge_key_and_form_fields(HttpStatusCode status, RailSend expected)
    {
        var run = Guid.NewGuid();
        var handler = new Handler(async request =>
        {
            Assert.Equal("/api/rails/jobs/image", request.RequestUri!.AbsolutePath);
            Assert.Equal("edge", request.Headers.GetValues("X-Edge-Key").Single());
            var text = await request.Content!.ReadAsStringAsync();
            Assert.Contains("name=deviceCode", text);
            Assert.Contains(run.ToString(), text);
            Assert.Contains("120.5", text);
            Assert.Contains("image/jpeg", text);
            return new HttpResponseMessage(status);
        });
        var client = new RailBackendClient(new Factory(handler),
            Options.Create(new EdgeGatewayOptions { BackendUrl = "https://cloud.example/", ApiKey = "edge" }),
            NullLogger<RailBackendClient>.Instance);

        var result = await client.UploadAsync(
            new RailImage(Device, Guid.NewGuid(), run, 120.5m, 40m), Board.Jpeg, default);

        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task Backend_rail_requests_prefer_the_registered_kiosk_session()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal("kiosk-secret", request.Headers.GetValues("X-Kiosk-Key").Single());
            Assert.False(request.Headers.Contains("X-Edge-Key"));
            return Task.FromResult(Reply("{\"success\":true,\"data\":null}"));
        });
        var client = new RailBackendClient(new Factory(handler),
            Options.Create(new EdgeGatewayOptions
            {
                BackendUrl = "https://cloud.example", KioskSecret = "kiosk-secret", ApiKey = "edge"
            }), NullLogger<RailBackendClient>.Instance);

        Assert.True((await client.GetJobAsync(Device, default)).Reached);
    }

    [Fact]
    public async Task Backend_job_reads_camel_case_and_report_sends_event_name()
    {
        var runId = Guid.NewGuid();
        var handler = new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Reply($$$"""{"success":true,"data":{"railId":"{{{Guid.NewGuid()}}}","kind":"home","runId":"{{{runId}}}","attempts":0,"speedPercent":50,"maxX":800,"maxZ":600,"homed":false}}""");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("homed", json.RootElement.GetProperty("event").GetString());
            Assert.Equal(Device, json.RootElement.GetProperty("deviceCode").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var client = new RailBackendClient(new Factory(handler),
            Options.Create(new EdgeGatewayOptions { BackendUrl = "http://localhost:5080", ApiKey = "edge" }),
            NullLogger<RailBackendClient>.Instance);

        var answer = await client.GetJobAsync(Device, default);
        Assert.True(answer.Reached);
        Assert.Null(answer.Corners);
        Assert.Equal((runId, "home", 50), (answer.Job!.RunId!.Value, answer.Job.Kind, answer.Job.SpeedPercent));
        Assert.Equal(RailSend.Accepted, await client.ReportAsync(new RailReport(Device, "homed"), default));
    }

    [Fact]
    public async Task Board_client_reads_status_sends_lean_command_and_checks_jpeg()
    {
        var picture = Board.Jpeg;
        var handler = new Handler(async request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/status":
                    return Reply("""{"deviceCode":"x","m1":0,"rail":{"state":"moving","homed":true,"x":12.5,"z":0,"lastId":"k-1","result":"","error":"","camera":true,"lamp":0}}""");
                case "/api/command":
                    Assert.NotNull(request.Content!.Headers.ContentLength);
                    Assert.Equal("""{"command":"lamp","on":1}""", await request.Content.ReadAsStringAsync());
                    return Reply("""{"success":false,"error":"busy"}""");
                default:
                    return new HttpResponseMessage { Content = new ByteArrayContent(picture) };
            }
        });
        var client = new RailBoardClient(new Factory(handler), NullLogger<RailBoardClient>.Instance);

        var state = await client.StatusAsync(Url, default);
        Assert.True(state!.Moving);
        Assert.Equal(12.5m, state.X);
        Assert.Equal(new BoardReply(true, false, "busy"),
            await client.SendAsync(Url, new BoardCommand("lamp", On: 1), default));
        Assert.Equal(picture, await client.CaptureAsync(Url, default));
        picture = [1, 2, 3, 4, 5, 6];
        Assert.Null(await client.CaptureAsync(Url, default));
    }

    private static HttpResponseMessage Reply(string json)
        => new() { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => answer(request);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Server : IRailBackend
    {
        public RailJob? Job;
        public int Asked;
        public bool Down;
        public bool StayReachableForJobs;
        public int DownForSends;
        public RailSend UploadAnswer = RailSend.Accepted;
        public Func<RailImage, RailSend>? UploadAnswerFor;
        public Func<RailReport, RailSend>? ReportAnswer;
        public Action? OnUpload;
        public Action<int>? OnAsk;
        public List<string> Events { get; } = [];
        public List<RailReport> Reports { get; } = [];
        public List<RailReport> LimitReports { get; } = [];
        public List<RailImage> Uploads { get; } = [];

        public string? NewCorners;
        public List<string?> HeldCorners { get; } = [];

        public Task<RailJobAnswer> GetJobAsync(string deviceCode, CancellationToken ct, string? corners = null)
        {
            Asked++;
            HeldCorners.Add(corners);
            OnAsk?.Invoke(Asked);
            return Task.FromResult(Down && !StayReachableForJobs
                ? new RailJobAnswer(false, null)
                : new RailJobAnswer(true, Job, Preview, NewCorners));
        }

        public bool Preview;
        public List<byte[]> Previews { get; } = [];

        public Task<RailSend> PreviewAsync(string deviceCode, byte[] jpeg, CancellationToken ct)
        {
            Previews.Add(jpeg);
            return Task.FromResult(RailSend.Accepted);
        }

        private bool Blocked()
        {
            if (Down)
                return true;
            if (DownForSends <= 0)
                return false;
            DownForSends--;
            return true;
        }

        public Task<RailSend> ReportAsync(RailReport report, CancellationToken ct)
        {
            if (report.Event == "limits")
            {
                LimitReports.Add(report);
                return Task.FromResult(RailSend.Accepted);
            }
            if (Blocked())
                return Task.FromResult(RailSend.Unreachable);
            Events.Add(report.Event);
            Reports.Add(report);
            return Task.FromResult(ReportAnswer?.Invoke(report) ?? RailSend.Accepted);
        }

        public Task<RailSend> UploadAsync(RailImage image, byte[] jpeg, CancellationToken ct)
        {
            if (Blocked())
                return Task.FromResult(RailSend.Unreachable);
            Events.Add("upload");
            Uploads.Add(image);
            OnUpload?.Invoke();
            return Task.FromResult(UploadAnswerFor?.Invoke(image) ?? UploadAnswer);
        }
    }

    private sealed class Board : IRailBoard
    {
        public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 0xFF, 0xD9];
        public bool Online = true;
        public bool Forgets;
        public int SilentReadsAfterCommand;
        public bool RefuseUnzero;
        public bool CompleteWithoutMoving;
        public bool ProgressWhileMoving;
        public bool ReportMachineCoordinates;
        public int? OpenAfterFirstMoveTrip;
        public bool LoseOriginOnTrip;
        public int MovingFor = 2;
        public string? Refuse;
        public byte[]? Picture = Jpeg;
        public BoardRail State = new("idle", true, 0, 0, null, null, null, true,
            LimitsEnabled: true, LimitOpen: 0);
        public List<BoardCommand> Commands { get; } = [];
        public List<string> Log { get; } = [];
        public Action<string>? OnCommand;
        private BoardCommand? _running;
        private BoardRail? _before;
        private int _left;

        public Task<BoardRail?> StatusAsync(string baseUrl, CancellationToken ct)
        {
            if (_running is not null && SilentReadsAfterCommand > 0)
            {
                SilentReadsAfterCommand--;
                return Task.FromResult<BoardRail?>(null);
            }
            if (!Online)
                return Task.FromResult<BoardRail?>(null);
            if (_running is { } command)
            {
                if (command.Command == "move" && OpenAfterFirstMoveTrip is int openAfterTrip)
                {
                    _running = null;
                    OpenAfterFirstMoveTrip = null;
                    var fault = State with { LastId = command.Id, Result = "fault", Error = "limit_top", LimitOpen = 8, Homed = !LoseOriginOnTrip };
                    State = fault with { LimitOpen = openAfterTrip };
                    return Task.FromResult<BoardRail?>(fault);
                }
                var done = _left-- <= 0;
                var x = command.Command == "jog" && command.Axis == "x"
                    ? CompleteWithoutMoving ? _before!.X : _before!.X + (done ? command.Distance ?? 0 : 0)
                    : done ? command.X ?? _before!.X : _before!.X + 1;
                var z = command.Command == "jog" && command.Axis == "z"
                    ? CompleteWithoutMoving ? _before!.Z : _before!.Z + (done ? command.Distance ?? 0 : 0)
                    : done ? command.Z ?? _before!.Z : _before!.Z + 1;
                if (done && command.Command == "home")
                    (x, z) = (0, 0);
                if (done && command.Command == "move" && ReportMachineCoordinates)
                    (x, z) = (-x, -z);
                if (ProgressWhileMoving && !done)
                {
                    x = _before!.X + MovingFor - _left;
                    z = _before.Z + MovingFor - _left;
                }
                State = new BoardRail(
                    done ? "idle" : "moving", true,
                    x, z,
                    Forgets ? null : command.Id, done ? "done" : "", null, true,
                    LimitsEnabled: State.LimitsEnabled, LimitOpen: State.LimitOpen);
            }
            return Task.FromResult<BoardRail?>(State);
        }

        public Task<BoardReply> SendAsync(string baseUrl, BoardCommand command, CancellationToken ct)
        {
            OnCommand?.Invoke(command.Command);
            Log.Add(command.Command == "lamp" ? $"lamp{command.On}" : command.Command);
            if (command.Command == "stop")
                _left = 0;
            if (command.Command is "lamp" or "stop")
                return Task.FromResult(new BoardReply(true, true, null));
            if (command.Command == "unzero")
            {
                if (RefuseUnzero)
                    return Task.FromResult(new BoardReply(true, false, "bad_request"));
                State = State with { Homed = false };
                return Task.FromResult(new BoardReply(true, true, null));
            }
            Commands.Add(command);
            if (Refuse is not null)
                return Task.FromResult(new BoardReply(true, false, Refuse));
            if (command.Command == "manual")
            {
                var release = command.On == 1;
                State = State with { Manual = release, Homed = !release && State.Homed };
                return Task.FromResult(new BoardReply(true, true, null));
            }
            if (command.Command == "limits")
            {
                State = State with { LimitsEnabled = command.On != 0, Error = null };
                return Task.FromResult(new BoardReply(true, true, null));
            }
            if (command.Command == "setzero")
            {
                State = new BoardRail("idle", true, 0, 0, "setzero", "", null, true);
                return Task.FromResult(new BoardReply(true, true, null));
            }
            _before = State;
            _running = command;
            _left = MovingFor;
            return Task.FromResult(new BoardReply(true, true, null));
        }

        public Task<byte[]?> CaptureAsync(string baseUrl, CancellationToken ct)
        {
            Log.Add("capture");
            return Task.FromResult(Picture);
        }
    }
}
