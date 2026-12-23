namespace CrabSenseKiosk.Services.Rail;

// 2026-11-29 20:30 (+07): tách phần khung ray camera khỏi EdgeCommandWorker.
// Máy chủ quyết định, kiosk điều phối, mạch ESP32-P4 chỉ chạy động cơ và chụp.

public sealed class RailOptions
{
    public const string SectionName = "Rail";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Khai sẵn địa chỉ mạch theo mã thiết bị, ví dụ "RailCam-AB12": "http://192.168.1.50".
    /// Dùng khi thử: không cần chờ mạch đăng ký và được duyệt.
    /// </summary>
    public Dictionary<string, string> Controllers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int PollMilliseconds { get; set; } = 1000;
    public int BoardPollMilliseconds { get; set; } = 300;

    /// <summary>Thời gian tối đa cho một lần di chuyển.</summary>
    public int MoveTimeoutSeconds { get; set; } = 180;

    /// <summary>Không hỏi được mạch quá thời gian này khi đang chạy thì coi là lỗi chuyển động.</summary>
    public int BoardLostSeconds { get; set; } = 10;

    /// <summary>Mất máy chủ quá thời gian này giữa một lượt thì báo "lost" (BR-86).</summary>
    public int LostAfterSeconds { get; set; } = 60;

    /// <summary>Thư mục giữ ảnh chưa gửi được.</summary>
    public string SpoolDirectory { get; set; } = "rail-spool";
}

public sealed record RailJob(
    Guid RailId,
    string Kind,
    Guid? BoxId,
    decimal? X,
    decimal? Z,
    string? Phase,
    string? Axis,
    decimal? Distance,
    Guid? RunId,
    int Attempts,
    int Retries,
    // 2026-11-30 22:54 (+07): phần trăm tốc độ tối đa của từng trục (1..100).
    int SpeedPercent,
    int SettleMs,
    bool UseIrLamp,
    decimal MaxX,
    decimal MaxZ,
    string? BoxCode,
    bool Homed,
    // 2026-11-29 20:57 (+07): mốc phát việc do máy chủ gửi.
    long? IssuedAt = null);

public sealed record RailReport(
    string DeviceCode,
    string Event,
    Guid? BoxId = null,
    Guid? RunId = null,
    decimal? X = null,
    decimal? Z = null,
    string? Reason = null,
    bool? LimitsEnabled = null,
    int? LimitOpen = null,
    decimal? MeasuredMaxX = null,
    decimal? MeasuredMaxZ = null);

public sealed record RailImage(
    string DeviceCode,
    Guid BoxId,
    Guid RunId,
    decimal? X,
    decimal? Z,
    DateTime? CapturedAtUtc = null);

/// <summary>Máy chủ nhận, từ chối hẳn (không gửi lại) hay đang không liên lạc được.</summary>
public enum RailSend
{
    Accepted,
    Rejected,
    Unreachable
}

// 2026-11-30 23:02 (+07): Preview = có người đang xem camera của khung trên web, cần gửi hình.
// 2026-12-01 21:56 (+07): Corners = bốn góc vừa ghi trên web, cần chuyển xuống controller giữ.
public sealed record RailJobAnswer(bool Reached, RailJob? Job, bool Preview = false, string? Corners = null);

/// <summary>Trạng thái chuyển động do mạch trả về trong GET /api/status.</summary>
public sealed record BoardRail(
    string State,
    bool Homed,
    decimal X,
    decimal Z,
    string? LastId,
    string? Result,
    string? Error,
    bool Camera,
    // 2026-11-30 22:54 (+07): mạch đang chỉnh tay (động cơ nhả lực). Mạch bản cũ không gửi thì là false.
    bool Manual = false,
    // 2026-12-01 21:56 (+07): bốn góc controller đang giữ. Controller bản cũ không gửi thì là null.
    string? Corners = null,
    bool? LimitsEnabled = null,
    int? LimitOpen = null,
    int? CalibrationPhase = null,
    decimal? MaxX = null,
    decimal? MaxZ = null,
    bool LimitObserving = false,
    int? LimitOpenMs = null,
    int? LimitOpenCount = null)
{
    public bool Moving => string.Equals(State, "moving", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Trả lời của mạch cho một lệnh. Reached = false khi không gọi được mạch.</summary>
public sealed record BoardReply(bool Reached, bool Success, string? Error);

public sealed record BoardCommand(
    string Command,
    string? Id = null,
    decimal? X = null,
    decimal? Z = null,
    string? Axis = null,
    decimal? Distance = null,
    int? Percent = null,
    decimal? MaxX = null,
    decimal? MaxZ = null,
    int? On = null,
    string? Data = null);

public interface IRailBackend
{
    /// <summary>corners: bốn góc controller đang giữ, chỉ gửi ở lần hỏi việc lúc rảnh để máy chủ biết và trả góc mới.</summary>
    Task<RailJobAnswer> GetJobAsync(string deviceCode, CancellationToken ct, string? corners = null);
    Task<RailSend> ReportAsync(RailReport report, CancellationToken ct);
    Task<RailSend> UploadAsync(RailImage image, byte[] jpeg, CancellationToken ct);
    /// <summary>Hình xem trực tiếp. Mất cũng không sao: không lưu, không gửi lại.</summary>
    Task<RailSend> PreviewAsync(string deviceCode, byte[] jpeg, CancellationToken ct);
}

public interface IRailBoard
{
    /// <summary>null khi không gọi được hoặc mạch không phải mạch khung ray.</summary>
    Task<BoardRail?> StatusAsync(string baseUrl, CancellationToken ct);
    Task<BoardReply> SendAsync(string baseUrl, BoardCommand command, CancellationToken ct);
    /// <summary>null khi camera không trả được ảnh JPEG.</summary>
    Task<byte[]?> CaptureAsync(string baseUrl, CancellationToken ct);
}
