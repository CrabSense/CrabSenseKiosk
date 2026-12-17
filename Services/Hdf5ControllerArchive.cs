using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using CrabSenseKiosk.Services.Rail;
using CrabSenseKiosk.Services.WaterBench;

namespace CrabSenseKiosk.Services;

public sealed class Hdf5ControllerArchive(Hdf5ArchiveJournal journal, ILogger<Hdf5ControllerArchive> logger)
    : BackgroundService
{
    private sealed record RailObservation(BoardRail? State, DateTimeOffset RecordedAt);
    private readonly ConcurrentDictionary<string, RailObservation> _rail = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<Hdf5ArchiveJournal.Sample[]> _pending =
        Channel.CreateBounded<Hdf5ArchiveJournal.Sample[]>(new BoundedChannelOptions(1024) { SingleReader = true });
    private long _dropped;

    internal void ObserveRail(string deviceCode, BoardRail? state, DateTimeOffset at)
    {
        var hadPrevious = _rail.TryGetValue(deviceCode, out var previous);
        if (!hadPrevious && state is null)
            return;

        var prior = previous?.State;
        var commandChanged = state is not null &&
            (state.LastId, state.Result) != (prior?.LastId, prior?.Result);
        var transition = !hadPrevious || (state is null) != (prior is null) ||
            (state?.State, state?.Homed, state?.Manual, state?.Error, state?.Camera) !=
            (prior?.State, prior?.Homed, prior?.Manual, prior?.Error, prior?.Camera) || commandChanged;
        var positionChanged = state is { Homed: true } &&
            (prior is null || state.X != prior.X || state.Z != prior.Z);
        var elapsed = previous is null ? TimeSpan.Zero : at - previous.RecordedAt;
        var periodic = state is not null && elapsed >= TimeSpan.FromMinutes(1);
        if (!transition && !periodic && (!positionChanged || elapsed < TimeSpan.FromSeconds(1)))
            return;

        var id = Guid.NewGuid().ToString("N");
        var ms = at.ToUnixTimeMilliseconds();
        var rows = new List<Hdf5ArchiveJournal.Sample>
            { Row("rail.connected", state is null ? 0 : 1, detail: state?.State) };
        if (state is not null)
        {
            rows.Add(Row("rail.homed", state.Homed ? 1 : 0));
            rows.Add(Row("rail.moving", state.Moving ? 1 : 0));
            rows.Add(Row("rail.manual", state.Manual ? 1 : 0));
            rows.Add(Row("rail.camera", state.Camera ? 1 : 0));
            rows.Add(Row("rail.board_fault", string.IsNullOrWhiteSpace(state.Error) ? 0 : 1, detail: state.Error));
            if (commandChanged && !string.IsNullOrWhiteSpace(state.LastId))
                rows.Add(Row("rail.command.id", 1, "text", state.LastId));
            if (commandChanged && !string.IsNullOrWhiteSpace(state.Result))
                rows.Add(Row("rail.command.result", 1, "text", state.Result));
            if (state.Homed)
            {
                rows.Add(Row("rail.position.x", (double)state.X, "mm"));
                rows.Add(Row("rail.position.z", (double)state.Z, "mm"));
            }
        }
        if (Enqueue(rows.ToArray()))
            _rail[deviceCode] = new(state, at);

        Hdf5ArchiveJournal.Sample Row(string field, double value, string unit = "state", string? detail = null) =>
            new(ms, "rail", deviceCode, field, value, unit, -1, id, ArchiveDetail(detail));
    }

    private static string? ArchiveDetail(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.Trim().EnumerateRunes())
        {
            if (Rune.IsControl(rune))
                continue;
            if (bytes + rune.Utf8SequenceLength > 256)
                break;
            result.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        return result.Length > 0 ? result.ToString() : null;
    }

    internal void RecordRailFailure(string deviceCode, string outcome, DateTimeOffset at) =>
        Enqueue([new(at.ToUnixTimeMilliseconds(), "rail", deviceCode, "rail.job." + outcome,
            1, "event", -1, Guid.NewGuid().ToString("N"))]);

    internal void ObserveRelays(string deviceCode, IEnumerable<(int Channel, bool On)> outputs, DateTimeOffset at)
    {
        var id = Guid.NewGuid().ToString("N");
        var ms = at.ToUnixTimeMilliseconds();
        Enqueue(outputs.Select(output => new Hdf5ArchiveJournal.Sample(ms, "relay", deviceCode,
            $"relay.{output.Channel}", output.On ? 1 : 0, "state", output.Channel, id)).ToArray());
    }

    internal void RecordWaterBenchDiagnostic(SensorDiagnosticUpload sample)
    {
        var at = sample.ObservedAt.AddMilliseconds(-sample.AgeMs).ToUnixTimeMilliseconds();
        var id = $"{sample.StationId:N}-{sample.Peer}-{sample.Boot}-{sample.Sequence}";
        var rows = new List<Hdf5ArchiveJournal.Sample>();
        Add("diagnostic.ph_pin_mv", sample.PhPinMv, "mV");
        Add("diagnostic.tds_pin_mv", sample.TdsPinMv, "mV");
        Add("diagnostic.rtd_raw", sample.RtdRaw, "raw");
        Add("diagnostic.rtd_fault", sample.RtdFault, "code");
        Add("diagnostic.calibrated", sample.Calibrated ? 1 : 0, "state");
        Add("diagnostic.age_ms", sample.AgeMs, "ms");
        Enqueue(rows.ToArray());

        void Add(string code, int? value, string unit)
        {
            if (value.HasValue)
                rows.Add(new(at, "waterbench-diagnostic", sample.Peer, code, value.Value, unit, -1, id));
        }
    }

    private bool Enqueue(Hdf5ArchiveJournal.Sample[] rows)
    {
        if (rows.Length == 0)
            return false;
        if (_pending.Writer.TryWrite(rows))
            return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Observations never block the hardware polling or movement loop on SQLite.
        await foreach (var rows in _pending.Reader.ReadAllAsync(stoppingToken))
        {
            var dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
                logger.LogWarning("HDF5 bỏ lỡ {Count} nhóm trạng thái khi hàng đợi thu thập đầy.", dropped);
            try { await journal.StageControllerObservationsAsync(rows, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Không ghi được trạng thái {Source} của {Device} vào HDF5.",
                    rows[0].Source, rows[0].DeviceCode);
            }
        }
    }
}
