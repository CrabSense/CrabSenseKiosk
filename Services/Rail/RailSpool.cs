using System.Text.Json;

namespace CrabSenseKiosk.Services.Rail;

// 2026-11-29 20:30 (+07): BR-86: giữ ảnh và báo cáo chưa gửi được trên đĩa để gửi lại sau,
// kể cả khi kiosk khởi động lại.

public sealed class RailSpool
{
    private const int MaxImages = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _folder;
    private readonly ILogger? _logger;
    private readonly object _gate = new();

    public RailSpool(string folder, ILogger? logger = null)
    {
        _folder = folder;
        _logger = logger;
        Directory.CreateDirectory(folder);
    }

    public void Save(RailImage image, byte[] jpeg)
    {
        lock (_gate)
        {
            // Ghi ảnh trước, thông tin sau: có tệp thông tin nghĩa là ảnh đã ghi đủ.
            Write(ImagePath(image.RunId), jpeg);
            Write(InfoPath(image.RunId), JsonSerializer.SerializeToUtf8Bytes(image, Json));
            Trim();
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
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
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

    private void Trim()
    {
        var infos = Directory.GetFiles(_folder, "img-*.json")
            .OrderBy(File.GetLastWriteTimeUtc)
            .ToList();
        foreach (var info in infos.Take(Math.Max(0, infos.Count - MaxImages)))
        {
            _logger?.LogWarning("Khung ray: kho ảnh chờ gửi đã đầy, xóa ảnh cũ nhất {Path}", info);
            File.Delete(info);
            File.Delete(Path.ChangeExtension(info, ".jpg"));
        }
    }
}
