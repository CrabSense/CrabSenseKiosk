using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrabSenseKiosk.Services.WaterBench;
using Microsoft.Extensions.Options;
using PureHDF;

namespace CrabSenseKiosk.Services;

public sealed class Hdf5ArchiveWorker(
    Hdf5ArchiveJournal journal, IHttpClientFactory clients, IOptions<EdgeGatewayOptions> settings,
    ILogger<Hdf5ArchiveWorker> logger, IOptions<WaterBenchOptions> waterBench, IHostEnvironment environment) : BackgroundService
{
    private sealed record Reply<T>(bool Success, T? Data);
    private sealed record Receipt(Guid FileId, string Sha256);
    private sealed record CloudPolicy(Guid KioskId, Guid Version, bool Enabled, bool IncludeSensors, bool IncludeUps,
        int IntervalMinutes, int MaxFileMiB, int KeepLocalDays, Guid? RequestedSealId, bool TestFileReceived,
        bool IncludeWaterBench);
    private static readonly JsonSerializerOptions SampleJson = new(JsonSerializerDefaults.Web);
    private DateTimeOffset _nextPolicyFetch;
    private DateTimeOffset _nextUpload;
    private DateTimeOffset _nextWaterBenchScan;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var gateway = settings.Value;
        var key = gateway.KioskSecret?.Trim();
        var heartbeat = KioskHeartbeatWorker.Endpoint(gateway.BackendUrl);
        if (string.IsNullOrEmpty(key) || heartbeat is null)
            return;

        using var http = clients.CreateClient("kiosk-hdf5");
        http.Timeout = TimeSpan.FromMinutes(3);
        var root = new Uri(heartbeat, "../kiosk-archives/edge/");
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(http, root, key, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("HDF5 Kiosk: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task RunOnceAsync(HttpClient http, Uri root, string key, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now >= _nextPolicyFetch)
        {
            _nextPolicyFetch = now.AddSeconds(30);
            using var refreshTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            refreshTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await RefreshPolicyAsync(http, root, key, refreshTimeout.Token); }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidDataException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug("Chưa lấy được cấu hình HDF5 từ BE: {Message}", ex.Message);
            }
        }

        var policy = await journal.GetPolicyAsync(ct);
        if (policy is null)
            return;

        if (policy is { Enabled: true, IncludeWaterBench: true } && now >= _nextWaterBenchScan)
        {
            _nextWaterBenchScan = now.AddSeconds(30);
            try { await ImportWaterBenchAsync(policy.KioskId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("HDF5 chưa đọc được hồ sơ WaterBench: {Type}", ex.GetType().Name);
            }
        }

        for (var index = 0; index < 8; index++)
        {
            var job = await journal.PrepareAsync(policy, now, ct);
            if (job is null)
                break;
            try { await SealAsync(journal, job, ct); }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                logger.LogWarning("HDF5 seal deferred {Job}: {Type}", job.Id, ex.GetType().Name);
                await journal.DeferAsync(job.Id, ct);
            }
        }

        if (now >= _nextUpload && await journal.PendingUploadAsync(policy, ct) is { } upload)
        {
            _nextUpload = now.AddSeconds(15);
            try
            {
                if (await UploadAsync(http, root, key, upload, ct))
                    _nextUpload = now;
                else
                    await journal.DeferAsync(upload.Id, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidDataException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug("Giữ file HDF5 để gửi lại: {Message}", ex.Message);
                await journal.DeferAsync(upload.Id, ct);
            }
        }
        await journal.CleanupAsync(policy, ct);
    }

    internal async Task RefreshPolicyAsync(HttpClient http, Uri root, string key, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, root, "policy", key);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<Reply<CloudPolicy>>(cancellationToken: ct);
        if (reply is not { Success: true, Data: { } policy } || policy.KioskId == Guid.Empty)
            throw new InvalidDataException("Không đọc được cấu hình HDF5 của Kiosk.");
        if (policy.IntervalMinutes is not (5 or 15 or 30 or 60 or 120 or 360 or 720 or 1440)
            || policy.MaxFileMiB is < 1 or > 32 || policy.KeepLocalDays is < 1 or > 90)
        {
            await ReportFailureAsync("invalid-policy");
            return;
        }
        try
        {
            if (policy.Enabled)
            {
                Directory.CreateDirectory(journal.DirectoryPath);
                using var probe = new FileStream(Path.Combine(journal.DirectoryPath, ".probe-" + Guid.NewGuid().ToString("N")),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
                probe.WriteByte(0);
                probe.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ReportFailureAsync("archive-directory");
            return;
        }
        Hdf5ArchiveJournal.Status status;
        try
        {
            await journal.SetPolicyAsync(new(policy.KioskId, policy.Version, policy.Enabled, policy.IncludeSensors,
                policy.IncludeUps, policy.IntervalMinutes, policy.MaxFileMiB, policy.KeepLocalDays,
                policy.TestFileReceived ? null : policy.RequestedSealId, policy.IncludeWaterBench), ct);
            status = await journal.GetStatusAsync(policy.KioskId, ct);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            await ReportFailureAsync("local-database");
            return;
        }
        if (policy.Version != Guid.Empty)
        {
            using var report = Request(HttpMethod.Post, root, "applied", key);
            report.Content = JsonContent.Create(new { policy.Version, status.PendingFiles, status.QueuedSamples,
                status.LocalFreeBytes, status.OldestSampleAt, status.LastUploadAt });
            using var acknowledged = await http.SendAsync(report, ct);
            acknowledged.EnsureSuccessStatusCode();
        }

        async Task ReportFailureAsync(string code)
        {
            logger.LogWarning("Kiosk không áp dụng được cấu hình HDF5 {Version}: {Code}", policy.Version, code);
            if (policy.Version == Guid.Empty)
                return;
            using var report = Request(HttpMethod.Post, root, "apply-failure", key);
            report.Content = JsonContent.Create(new { policy.Version, Code = code });
            using var acknowledged = await http.SendAsync(report, ct);
            acknowledged.EnsureSuccessStatusCode();
        }
    }

    private async Task ImportWaterBenchAsync(Guid kioskId, CancellationToken ct)
    {
        var options = waterBench.Value;
        if (!options.Enabled || options.BackendStationId == Guid.Empty)
            return;
        var path = Path.Combine(environment.ContentRootPath, options.EvidenceDirectory);
        if (!Directory.Exists(path))
            return;

        var count = 0;
        var files = Directory.EnumerateFiles(path, "nh3-evidence-*.json")
            .Select(file => (file, id: BenchSyncQueue.TryFileId(Path.GetFileName(file), "nh3-evidence-", out var id)
                ? id : Guid.Empty)).Where(item => item.id != Guid.Empty);
        foreach (var batch in files.Chunk(256))
        {
            var imported = await journal.WaterBenchEventsAsync(kioskId, ct, batch.Select(x => x.id).ToArray());
            foreach (var (file, id) in batch)
            {
                ct.ThrowIfCancellationRequested();
                if (imported.Contains(id))
                    continue;
                Nh3EvidenceEvent? evidence;
                try
                {
                    evidence = BenchCommandAudit.Object(BenchCommandAudit.Read(file, 16384))
                        .Deserialize<Nh3EvidenceEvent>(SampleJson);
                    if (evidence is null || evidence.EventId != id || evidence.StationId != options.BackendStationId
                        || evidence.MasterHardwareId != options.MasterHardwareId || evidence.SlaveHardwareId != options.SlaveHardwareId)
                        continue;
                    Nh3EvidencePolicy.Validate(evidence);
                }
                catch (Exception ex) when (ex is FormatException or JsonException or IOException)
                {
                    logger.LogDebug("HDF5 bỏ qua hồ sơ WaterBench chưa đọc được: {EventId}", id);
                    continue;
                }

                var samples = new List<Hdf5ArchiveJournal.Sample>(2);
                if (evidence.Sample is { } sample)
                {
                    if (sample.Ph is { } ph)
                        samples.Add(Row("nh3.sample.ph", ph, "pH", evidence.ClockEstimate?.EstimatedPhObservationUtc));
                    if (sample.TemperatureC is { } temperature)
                        samples.Add(Row("nh3.sample.temperature", temperature, "°C", evidence.ClockEstimate?.EstimatedTemperatureObservationUtc));
                }
                await journal.StageWaterBenchAsync(kioskId, id, samples, ct);
                if (++count >= 100)
                    return;

                Hdf5ArchiveJournal.Sample Row(string code, decimal value, string unit, DateTimeOffset? observed) =>
                    new((observed ?? evidence.ReceivedAt).ToUnixTimeMilliseconds(), "waterbench",
                        evidence.StationId.ToString("D"), code, (double)value, unit, -1, id.ToString("D"));
            }
        }
    }

    internal static async Task SealAsync(Hdf5ArchiveJournal journal, Hdf5ArchiveJournal.Job job, CancellationToken ct)
    {
        Directory.CreateDirectory(journal.DirectoryPath);
        var path = Path.Combine(journal.DirectoryPath, job.Id + ".h5");
        var samples = await journal.SamplesAsync(job.Id, ct);
        var count = samples.Count;
        if (count == 0)
            throw new InvalidDataException("File HDF5 chưa có mẫu để đóng gói.");
        var temp = path + ".tmp";
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                File.Delete(temp);
                Write(temp, samples.Take(count).ToArray());
                if (new FileInfo(temp).Length <= job.MaxFileMiB * 1024L * 1024L)
                    break;
                if (count == 1 || job.Sealed)
                    throw new InvalidDataException("Một mẫu HDF5 vượt giới hạn file.");
                count /= 2;
            }
            if (count < samples.Count)
                await journal.SplitAsync(job.Id, count, ct);
            using (var disk = new FileStream(temp, FileMode.Open, FileAccess.Write, FileShare.None))
                disk.Flush(flushToDisk: true);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        await journal.SealAsync(job.Id, ct);
    }

    internal async Task<bool> UploadAsync(HttpClient http, Uri root, string key,
        Hdf5ArchiveJournal.Job job, CancellationToken ct)
    {
        var path = Path.Combine(journal.DirectoryPath, job.Id + ".h5");
        if (!File.Exists(path))
            await SealAsync(journal, job, ct);
        string digest;
        await using (var file = File.OpenRead(path))
            digest = Convert.ToHexString(await SHA256.HashDataAsync(file, ct)).ToLowerInvariant();
        var samples = await journal.SamplesAsync(job.Id, ct);
        await using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            await JsonSerializer.SerializeAsync(gzip, samples, SampleJson, ct);
        compressed.Position = 0;

        using var request = Request(HttpMethod.Post, root, $"files/{job.Id}/samples", key);
        request.Headers.Add("X-Hdf5-Sha256", digest);
        request.Content = new StreamContent(compressed);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict
            or System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // Replace rejected bytes atomically. Keep the original if rebuilding fails.
            await SealAsync(journal, job, ct);
        }
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<Reply<Receipt>>(cancellationToken: ct);
        if (reply is not { Success: true, Data: { } receipt } || receipt.FileId != Guid.Parse(job.Id)
            || !string.Equals(receipt.Sha256, digest, StringComparison.OrdinalIgnoreCase))
            return false;
        await journal.ConfirmAsync(job.Id, ct);
        return true;
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri root, string path, string key)
    {
        var request = new HttpRequestMessage(method, new Uri(root, path));
        request.Headers.Add("X-Kiosk-Key", key);
        return request;
    }

    internal static void Write(string path, IReadOnlyList<Hdf5ArchiveJournal.Sample> samples)
    {
        byte[,] Text(Func<Hdf5ArchiveJournal.Sample, string> select)
        {
            var values = samples.Select(sample => Encoding.UTF8.GetBytes(select(sample))).ToArray();
            var width = Math.Max(1, values.Max(value => value.Length));
            if (width > 256)
                throw new InvalidDataException("Mẫu có trường văn bản dài quá 256 byte.");
            var data = new byte[values.Length, width];
            for (var row = 0; row < values.Length; row++)
                for (var column = 0; column < values[row].Length; column++)
                    data[row, column] = values[row][column];
            return data;
        }

        var measurements = new H5Group
        {
            ["time_unix_ms"] = samples.Select(x => x.TimeMs).ToArray(),
            ["value"] = samples.Select(x => x.Value).ToArray(),
            ["pin"] = samples.Select(x => x.Pin).ToArray(),
            ["source"] = Text(x => x.Source),
            ["device_code"] = Text(x => x.DeviceCode),
            ["sensor_code"] = Text(x => x.SensorCode),
            ["unit"] = Text(x => x.Unit),
            ["event_id"] = Text(x => x.EventId)
        };
        var hasDetail = samples.Any(x => !string.IsNullOrEmpty(x.Detail));
        if (hasDetail)
            measurements["detail"] = Text(x => x.Detail ?? "");
        var file = new H5File
        {
            ["schema_version"] = hasDetail ? 2 : 1,
            ["measurements"] = measurements
        };
        file.Write(path);
    }
}
