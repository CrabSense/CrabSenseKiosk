using System.Text.Json;

namespace CrabSenseKiosk.Services.Rail;

// 2026-11-29 20:30 (+07): BR-86: giữ ảnh và báo cáo chưa gửi được trên đĩa để gửi lại sau,
// kể cả khi kiosk khởi động lại.
// 2026-11-29 23:00 (+07): không tự xóa ảnh chưa gửi thành công: ghi hẳn xuống đĩa, cứu tệp ghi dở,
// ảnh bị máy chủ từ chối chuyển vào thư mục "rejected" và được thử lại khi kiosk chạy lên.

public sealed class RailSpool
{
    private const int ManyImages = 500;
    private const string RejectedFolder = "rejected";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _folder;
    private readonly ILogger? _logger;
    private readonly object _gate = new();

    public RailSpool(string folder, ILogger? logger = null)
    {
        _folder = folder;
        _logger = logger;
        Directory.CreateDirectory(folder);
        RecoverUnfinished();
        RetryRejected();
    }

    public void Save(RailImage image, byte[] jpeg)
    {
        lock (_gate)
        {
            // Persist the manifest before the image so recovery can identify a completed JPEG.
            var manifest = InfoPath(image.RunId);
            Write(manifest + ".pending", JsonSerializer.SerializeToUtf8Bytes(image, Json));
            Write(ImagePath(image.RunId), jpeg);
            File.Move(manifest + ".pending", manifest, overwrite: true);
            var waiting = Directory.GetFiles(_folder, "img-*.json").Length;
            if (waiting > ManyImages)
                _logger?.LogWarning(
                    "Khung ray: đang có {Count} ảnh chờ gửi trong {Folder}. Kiểm tra máy chủ và dung lượng đĩa.",
                    waiting, _folder);
        }
    }

    /// <summary>Mã thiết bị còn ảnh hoặc báo cáo chờ gửi, kể cả khi mạch đang tắt.</summary>
    public IReadOnlyList<string> Devices()
    {
        lock (_gate)
        {
            return Directory.EnumerateFiles(_folder, "img-*.json")
                .Select(path => Read<RailImage>(path)?.DeviceCode)
                .Concat(Directory.EnumerateFiles(_folder, "report-*.json")
                    .Select(path => Read<RailReport>(path)?.DeviceCode))
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Select(code => code!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Ảnh gửi chưa được: xếp xuống cuối hàng để không chặn các ảnh khác.</summary>
    public void Postpone(Guid runId)
    {
        lock (_gate)
        {
            var path = InfoPath(runId);
            if (File.Exists(path))
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
    }

    /// <summary>Máy chủ từ chối ảnh: không xóa, chuyển sang thư mục "rejected".</summary>
    public void SetAside(Guid runId)
    {
        lock (_gate)
        {
            var folder = Path.Combine(_folder, RejectedFolder);
            Directory.CreateDirectory(folder);
            // Ảnh chuyển trước, thông tin sau: dừng giữa chừng thì ảnh vẫn còn trên đĩa.
            foreach (var path in new[] { ImagePath(runId), InfoPath(runId) })
            {
                if (File.Exists(path))
                    File.Move(path, Path.Combine(folder, Path.GetFileName(path)), overwrite: true);
            }
            _logger?.LogWarning(
                "Khung ray: máy chủ không nhận ảnh của lượt {Run}. Ảnh được giữ trong {Folder}.",
                runId, folder);
        }
    }

    public IReadOnlyList<RailImage> Pending(string deviceCode)
    {
        lock (_gate)
        {
            return Directory.EnumerateFiles(_folder, "img-*.json")
                .OrderBy(File.GetLastWriteTimeUtc)
                .Select(path => Read<RailImage>(path))
                .Where(image => image is not null
                    && string.Equals(image.DeviceCode, deviceCode, StringComparison.OrdinalIgnoreCase))
                .Select(image => image!)
                .ToList();
        }
    }

    public byte[]? Picture(Guid runId)
    {
        lock (_gate)
        {
            var path = ImagePath(runId);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
    }

    public void Remove(Guid runId)
    {
        lock (_gate)
        {
            File.Delete(InfoPath(runId));
            File.Delete(ImagePath(runId));
        }
    }

    /// <summary>Báo cáo quan trọng chưa tới được máy chủ ("lost" hoặc "fault").</summary>
    public void KeepReport(RailReport report)
    {
        lock (_gate)
            Write(ReportPath(report.DeviceCode), JsonSerializer.SerializeToUtf8Bytes(report, Json));
    }

    public RailReport? KeptReport(string deviceCode)
    {
        lock (_gate)
        {
            var path = ReportPath(deviceCode);
            return File.Exists(path) ? Read<RailReport>(path) : null;
        }
    }

    public void ForgetReport(string deviceCode)
    {
        lock (_gate)
            File.Delete(ReportPath(deviceCode));
    }

    private string ImagePath(Guid runId) => Path.Combine(_folder, $"img-{runId:N}.jpg");
    private string InfoPath(Guid runId) => Path.Combine(_folder, $"img-{runId:N}.json");

    private string ReportPath(string deviceCode)
    {
        var safe = new string(deviceCode.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        return Path.Combine(_folder, $"report-{safe.ToLowerInvariant()}.json");
    }

    private static void Write(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            // Đẩy hẳn xuống đĩa trước khi đổi tên, để mất điện không để lại tệp rỗng.
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    // Kiosk tắt ngang giữa lúc ghi: tệp tạm đã đủ nội dung thì nhận lại.
    private void RecoverUnfinished()
    {
        foreach (var temp in Directory.GetFiles(_folder, "*.tmp"))
        {
            var path = temp[..^4];
            if (File.Exists(path))
                continue;
            try
            {
                var bytes = File.ReadAllBytes(temp);
                if (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                {
                    if (!RailBoardClient.IsJpeg(bytes))
                        continue;
                }
                else
                {
                    using var _ = JsonDocument.Parse(bytes);
                }
                File.Move(temp, path);
                _logger?.LogWarning("Khung ray: nhận lại tệp ghi dở {Path}", path);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _logger?.LogWarning("Khung ray: không nhận lại được {Path}: {Message}", temp, ex.Message);
            }
        }
        foreach (var manifest in Directory.GetFiles(_folder, "img-*.json.pending"))
        {
            var info = manifest[..^8];
            if (File.Exists(Path.ChangeExtension(info, ".jpg")))
                File.Move(manifest, info, overwrite: true);
        }
    }

    // Mỗi lần kiosk chạy lên, ảnh từng bị từ chối được gửi thử lại một lần (ví dụ sau khi sửa máy chủ).
    public void RetryRejected()
    {
        lock (_gate)
        {
            var folder = Path.Combine(_folder, RejectedFolder);
            if (!Directory.Exists(folder)) return;
            foreach (var info in Directory.GetFiles(folder, "img-*.json"))
            {
                var picture = Path.ChangeExtension(info, ".jpg");
                var target = Path.Combine(_folder, Path.GetFileName(info));
                var targetPicture = Path.ChangeExtension(target, ".jpg");
                if (!File.Exists(picture) || File.Exists(target) || File.Exists(targetPicture)) continue;
                File.Move(picture, targetPicture);
                File.Move(info, target);
            }
        }
    }

    private T? Read<T>(string path) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger?.LogWarning("Khung ray: bỏ qua tệp hỏng {Path}: {Message}", path, ex.Message);
            return null;
        }
    }
}
