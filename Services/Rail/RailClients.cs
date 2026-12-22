using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.Rail;

// Gọi máy chủ bằng phiên Kiosk đã đăng ký và gọi mạch khung ray trong mạng trại.

public sealed class RailBackendClient : IRailBackend
{
    public const string HttpName = "rail-backend";

    private readonly IHttpClientFactory _clients;
    private readonly EdgeGatewayOptions _options;
    private readonly ILogger<RailBackendClient> _logger;

    public RailBackendClient(
        IHttpClientFactory clients,
        IOptions<EdgeGatewayOptions> options,
        ILogger<RailBackendClient> logger)
    {
        _clients = clients;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<RailJobAnswer> GetJobAsync(string deviceCode, CancellationToken ct, string? corners = null)
    {
        // 2026-12-01 21:56 (+07): kèm bốn góc controller đang giữ.
        var held = corners is null ? "" : $"&corners={Uri.EscapeDataString(corners)}";
        if (Url($"/api/rails/jobs?deviceCode={Uri.EscapeDataString(deviceCode)}{held}") is not { } url)
            return new RailJobAnswer(false, null);
        try
        {
            using var request = Request(HttpMethod.Get, url);
            using var response = await SendAsync(request, TimeSpan.FromSeconds(8), ct);
            if (!response.IsSuccessStatusCode)
            {
                Explain("hỏi việc", response.StatusCode);
                return new RailJobAnswer(false, null);
            }
            var body = await response.Content.ReadFromJsonAsync<Envelope<RailJob>>(cancellationToken: ct);
            var write = response.Headers.TryGetValues("X-Rail-Corners", out var values)
                ? values.FirstOrDefault()
                : null;
            return new RailJobAnswer(true, body?.Data, response.Headers.Contains("X-Rail-Preview"), write);
        }
        catch (Exception ex) when (Transient(ex, ct))
        {
            _logger.LogWarning("Khung ray: không hỏi được việc từ máy chủ: {Message}", ex.Message);
            return new RailJobAnswer(false, null);
        }
    }

    public Task<RailSend> ReportAsync(RailReport report, CancellationToken ct)
        => PostAsync(
            "/api/rails/jobs/report",
            () => JsonContent.Create(report),
            $"báo \"{report.Event}\"",
            TimeSpan.FromSeconds(8),
            ct);

    public Task<RailSend> UploadAsync(RailImage image, byte[] jpeg, CancellationToken ct)
        => PostAsync(
            "/api/rails/jobs/image",
            () =>
            {
                var form = new MultipartFormDataContent
                {
                    { new StringContent(image.DeviceCode), "deviceCode" },
                    { new StringContent(image.BoxId.ToString()), "boxId" },
                    { new StringContent(image.RunId.ToString()), "runId" }
                };
                if (image.CapturedAtUtc is DateTime captured)
                    form.Add(new StringContent(captured.ToUniversalTime().ToString("O")), "capturedAtUtc");
                if (image.X is decimal x)
                    form.Add(new StringContent(x.ToString(CultureInfo.InvariantCulture)), "x");
                if (image.Z is decimal z)
                    form.Add(new StringContent(z.ToString(CultureInfo.InvariantCulture)), "z");
                var file = new ByteArrayContent(jpeg);
                file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                form.Add(file, "file", $"rail-{image.RunId:N}.jpg");
                return form;
            },
            "gửi ảnh",
            TimeSpan.FromSeconds(60),
            ct);

    // 2026-11-30 23:02 (+07): gửi hình camera đang thấy cho người đang xem trên web.
    public Task<RailSend> PreviewAsync(string deviceCode, byte[] jpeg, CancellationToken ct)
        => PostAsync(
            "/api/rails/jobs/preview",
            () =>
            {
                var form = new MultipartFormDataContent
                {
                    { new StringContent(deviceCode), "deviceCode" }
                };
                var file = new ByteArrayContent(jpeg);
                file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                form.Add(file, "file", "preview.jpg");
                return form;
            },
            "gửi hình xem trực tiếp",
            TimeSpan.FromSeconds(15),
            ct);

    private async Task<RailSend> PostAsync(
        string path, Func<HttpContent> content, string what, TimeSpan timeout, CancellationToken ct)
    {
        if (Url(path) is not { } url)
            return RailSend.Unreachable;
        try
        {
            using var request = Request(HttpMethod.Post, url);
            request.Content = content();
            using var response = await SendAsync(request, timeout, ct);
            if (response.IsSuccessStatusCode)
                return RailSend.Accepted;
            var text = await response.Content.ReadAsStringAsync(ct);
            Explain(what, response.StatusCode, text);
            // Lượt đã đổi hoặc dữ liệu không hợp lệ: gửi lại cũng bị từ chối.
            return response.StatusCode is HttpStatusCode.BadRequest
                or HttpStatusCode.NotFound
                or HttpStatusCode.Conflict
                or HttpStatusCode.RequestEntityTooLarge
                or HttpStatusCode.UnsupportedMediaType
                ? RailSend.Rejected
                : RailSend.Unreachable;
        }
        catch (Exception ex) when (Transient(ex, ct))
        {
            _logger.LogWarning("Khung ray: không {What} được: {Message}", what, ex.Message);
            return RailSend.Unreachable;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        var client = _clients.CreateClient(HttpName);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        return await client.SendAsync(request, limit.Token);
    }

    private string? Url(string path)
    {
        var backend = _options.BackendUrl.Trim().TrimEnd('/');
        return backend.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || backend.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? backend + path
            : null;
    }

    private HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(_options.KioskSecret))
            request.Headers.Add("X-Kiosk-Key", _options.KioskSecret);
        else if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            request.Headers.Add("X-Edge-Key", _options.ApiKey);
        return request;
    }

    private void Explain(string what, HttpStatusCode status, string? body = null)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            _logger.LogError(
                "Khung ray: máy chủ từ chối phiên Kiosk hoặc khóa edge khi {What} ({Status}).",
                what, (int)status);
        else
            _logger.LogWarning(
                "Khung ray: máy chủ trả {Status} khi {What}. {Body}",
                (int)status, what, body is { Length: > 300 } ? body[..300] : body);
    }

    internal static bool Transient(Exception ex, CancellationToken ct)
        => !ct.IsCancellationRequested
           && ex is HttpRequestException or TaskCanceledException or OperationCanceledException
               or JsonException or IOException;

    private sealed class Envelope<T>
    {
        public bool Success { get; set; }
        public T? Data { get; set; }
    }
}

public sealed class RailBoardClient : IRailBoard
{
    public const string HttpName = "rail-board";
    private const int MaxImageBytes = 20 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<RailBoardClient> _logger;

    public RailBoardClient(IHttpClientFactory clients, ILogger<RailBoardClient> logger)
    {
        _clients = clients;
        _logger = logger;
    }

    public async Task<BoardRail?> StatusAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var limit = Limit(ct, TimeSpan.FromSeconds(3));
            using var response = await _clients.CreateClient(HttpName)
                .GetAsync($"{baseUrl}/api/status", limit.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            var body = await response.Content.ReadFromJsonAsync<StatusBody>(Json, limit.Token);
            return body?.Rail;
        }
        catch (Exception ex) when (RailBackendClient.Transient(ex, ct))
        {
            _logger.LogDebug("Khung ray: mạch {Url} chưa trả lời: {Message}", baseUrl, ex.Message);
            return null;
        }
    }

    public async Task<BoardReply> SendAsync(string baseUrl, BoardCommand command, CancellationToken ct)
    {
        try
        {
            using var limit = Limit(ct, TimeSpan.FromSeconds(4));
            // Mạch cần Content-Length, nên gửi chuỗi dựng sẵn thay vì gửi từng khúc.
            using var content = new StringContent(
                JsonSerializer.Serialize(command, Json), System.Text.Encoding.UTF8, "application/json");
            using var response = await _clients.CreateClient(HttpName)
                .PostAsync($"{baseUrl}/api/command", content, limit.Token);
            if (!response.IsSuccessStatusCode)
                return new BoardReply(true, false, $"http_{(int)response.StatusCode}");
            var body = await response.Content.ReadFromJsonAsync<CommandBody>(Json, limit.Token);
            return new BoardReply(true, body?.Success == true, body?.Error);
        }
        catch (Exception ex) when (RailBackendClient.Transient(ex, ct))
        {
            _logger.LogWarning("Khung ray: không gửi được lệnh {Command} tới mạch: {Message}",
                command.Command, ex.Message);
            return new BoardReply(false, false, "unreachable");
        }
    }

    public async Task<byte[]?> CaptureAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var limit = Limit(ct, TimeSpan.FromSeconds(15));
            using var response = await _clients.CreateClient(HttpName).GetAsync(
                $"{baseUrl}/api/capture", HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentLength > MaxImageBytes)
            {
                _logger.LogWarning("Khung ray: mạch trả {Status} khi chụp", (int)response.StatusCode);
                return null;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[32 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, limit.Token)) > 0)
            {
                if (buffer.Length + read > MaxImageBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            return IsJpeg(bytes) ? bytes : null;
        }
        catch (Exception ex) when (RailBackendClient.Transient(ex, ct))
        {
            _logger.LogWarning("Khung ray: không lấy được ảnh từ mạch: {Message}", ex.Message);
            return null;
        }
    }

    internal static bool IsJpeg(byte[] bytes)
        => bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8
           && bytes[^2] == 0xFF && bytes[^1] == 0xD9;

    private static CancellationTokenSource Limit(CancellationToken ct, TimeSpan time)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(time);
        return source;
    }

    private sealed class StatusBody
    {
        public BoardRail? Rail { get; set; }
    }

    private sealed class CommandBody
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
    }
}
