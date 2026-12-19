using System.IO.Pipes;
using System.Text.Json;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed record LocalTwinSnapshot(string State, string MasterHardwareId, string SlaveHardwareId,
    bool Master, bool Slave, Guid ConnectionId, string? BootId, DateTimeOffset SentAt, TwinReading? Reading,
    bool PhysicalFlowMeasured = false);

public sealed partial class WaterBenchSession
{
    internal LocalTwinSnapshot? ReadLocalTwin()
    {
        lock (_gate)
        {
            if (!_options.Enabled || !_options.EnableLocalTwin) return null;
            static bool Outputs(JsonElement? manifest) => manifest is {} json &&
                json.TryGetProperty("outputsEnabled", out var bit) && bit.ValueKind == JsonValueKind.True;

            var now = DateTimeOffset.UtcNow;
            var state = !Identified ? "boards" : _fault ? "inspection" :
                !Outputs(_master) || !Outputs(_slave) ? "disabled" :
                _boot is null ? "handshake" : "signals";
            var reading = state == "signals" ? Twin.Read(now) : null;
            if (reading is not null) state = reading.Linked ? "live" : "disconnected";
            return new(state, _options.MasterHardwareId, _options.SlaveHardwareId, _master.HasValue,
                _slave.HasValue, _connection, _boot, now, state == "live" ? reading : null);
        }
    }
}

// One local viewer per Windows user. Node opens a duplex pipe, but the Kiosk
// never reads from it. A slow or absent viewer cannot block the device session.
internal sealed class LocalBenchTwinWorker(WaterBenchSession session, ILogger<LocalBenchTwinWorker> log)
    : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string PipeName = "CrabSense.WaterBench.View.v1";

    internal async Task ServeAsync(string name, CancellationToken ct)
    {
        await using var stream = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1024, 4096);
        await stream.WaitForConnectionAsync(ct);
        while (!ct.IsCancellationRequested && session.ReadLocalTwin() is {} sample)
        {
            var line = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(sample, Json) + "\n");
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
            write.CancelAfter(TimeSpan.FromSeconds(1));
            await stream.WriteAsync(line, write.Token);
            await Task.Delay(200, ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await ServeAsync(PipeName, ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException) { /* The local viewer can close at any time. */ }
            catch (UnauthorizedAccessException)
            {
                log.LogWarning("Local WaterBench viewer pipe is not available for this user.");
                return;
            }
            await Task.Delay(500, ct);
        }
    }
}
