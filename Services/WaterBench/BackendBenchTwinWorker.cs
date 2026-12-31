using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed record TwinChange(long Sequence, DateTimeOffset At, int Local, int Dosing, int Vial, int? RelayMask = null);
internal sealed record TwinReading(long Sequence, DateTimeOffset ObservedAt, bool Linked, int Local,
    int Dosing, int Vial, TwinChange[] Recent, int? RelayMask = null);

// Accessed under WaterBenchSession's gate. Keep short pulses even when an
// upload is in flight. There is deliberately no persisted backlog or replay.
internal sealed class BenchTwinBuffer
{
    private sealed record Board(int Output, bool Linked, int Vial, DateTimeOffset At, int RelayMask);
    private Board? _master, _slave;
    private long _sequence;
    private DateTimeOffset _lastSignal;
    private TwinReading? _latest;
    private readonly Queue<TwinChange> _recent = new();
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(1);

    internal ValueTask<bool> WaitAsync(CancellationToken ct) => _signal.Reader.ReadAsync(ct);

    internal void Reset()
    {
        _master = _slave = null;
        _latest = null;
        _recent.Clear();
    }

    internal void Observe(bool master, string line, DateTimeOffset at)
    {
        // Revision 3 masters send a three-digit decimal mask. V1 carries one output.
        bool grouped = master && line.Length == 16 && line.StartsWith("TWIN 2 ",StringComparison.Ordinal) && line[12]==' ';
        if ((!grouped && (line.Length != 12 || !line.StartsWith("TWIN 1 ", StringComparison.Ordinal))) ||
            line[8] != ' ' || line[10] != ' ' || line[9] is not ('0' or '1') ||
            line[7] is < '0' or > '8' || line[11] is < '0' or > '3' ||
            (master ? line[7]=='1' || line[7]=='6' && line[11]!='0' : line[7]=='8' || line[11]!='0'))
        {
            Reset();
            return;
        }
        int output=line[7]-'0', vialId=line[11]-'0';
        int single=output==0?0:1<<(output-1), mask=single;
        if (grouped && (!int.TryParse(line.AsSpan(13),System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out mask) ||
            mask!=single && (vialId!=0 || output==0 ||
                (mask==60 ? output!=6 : (mask & ~28)!=0 || (mask & -mask)!=single))))
        {
            Reset();
            return;
        }
        var sample = new Board(output,line[9]=='1',vialId,at,master?mask:0);
        if (master) _master = sample; else _slave = sample;
        if (_master is null || _slave is null) return;
        var oldest = _master.At < _slave.At ? _master.At : _slave.At;
        if (at-oldest > TimeSpan.FromSeconds(2)) { Reset(); return; }
        var linked = _master.Linked && _slave.Linked && (_master.Output == 0 || _slave.Output == 0);
        int local = linked ? _master.Output : 0, dosing = linked ? _slave.Output : 0;
        int vial = linked ? _master.Vial : 0, relayMask = linked ? _master.RelayMask : 0;
        bool changed = _latest is null || _latest.Linked != linked || _latest.Local != local ||
            _latest.Dosing != dosing || _latest.Vial != vial || _latest.RelayMask != relayMask;
        if (!changed && at-_lastSignal < TimeSpan.FromMilliseconds(650)) return;
        _lastSignal = at;
        _sequence++;
        if (!linked) _recent.Clear();
        else if (changed)
        {
            if (_recent.Count >= 12) _recent.Dequeue();
            _recent.Enqueue(new(_sequence,at,local,dosing,vial,relayMask));
        }
        _latest = new(_sequence,oldest,linked,local,dosing,vial,_recent.ToArray(),relayMask);
        _signal.Writer.TryWrite(true);
    }

    internal TwinReading? Read(DateTimeOffset now) =>
        _latest is {} r && now >= r.ObservedAt && now-r.ObservedAt < TimeSpan.FromSeconds(2) ? r : null;
}

public sealed partial class WaterBenchSession
{
    internal BenchTwinBuffer Twin { get; } = new();

    internal object? ReadTwin(int configurationVersion)
    {
        lock (_gate)
        {
            if (_fault || !Identified || _boot is null || Twin.Read(DateTimeOffset.UtcNow) is not {} reading)
                return null;
            return new {
                stationId = _options.BackendStationId, configurationVersion, connectionId = _connection,
                bootId = _boot, masterHardwareId = _options.MasterHardwareId,
                slaveHardwareId = _options.SlaveHardwareId, reading
            };
        }
    }
}

public sealed class BackendBenchTwinWorker(IHttpClientFactory clients, IOptions<EdgeGatewayOptions> gateway,
    IOptions<WaterBenchOptions> options, WaterBenchSession session, BenchSchedule schedule,
    ILogger<BackendBenchTwinWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var cfg = options.Value;
        var origin = BackendBenchControlWorker.Endpoint(gateway.Value.BackendUrl);
        if (!cfg.Enabled || !cfg.EnableBackendControl || !cfg.EnableSupervisedControl || !cfg.UseBackendSchedule ||
            cfg.BackendStationId == Guid.Empty || origin is null) return;
        var endpoint = new Uri(origin, "/api/edge/water-bench/twin");
        while (!ct.IsCancellationRequested)
        {
            await session.Twin.WaitAsync(ct);
            var body = session.ReadTwin(schedule.BackendConfigurationVersion);
            if (body is null) continue;
            try
            {
                var key = gateway.Value.KioskSecret;
                if (BackendBenchControlWorker.Endpoint(gateway.Value.BackendUrl) != origin ||
                    string.IsNullOrWhiteSpace(key) || key.Length > 4096 || key.Any(char.IsControl)) continue;
                // Same validated HTTPS host and no-redirect policy as control.
                // This worker never accepts a command in the response.
                using var client = clients.CreateClient(BackendBenchControlWorker.HttpName);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(1700));
                using var request = new HttpRequestMessage(HttpMethod.Post,endpoint) { Content = JsonContent.Create(body) };
                request.Headers.Add("X-Kiosk-Key",key.Trim());
                using var response = await client.SendAsync(request,timeout.Token);
                response.EnsureSuccessStatusCode();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                log.LogDebug("Twin observation skipped: {Type}",ex.GetType().Name);
                await Task.Delay(1000,ct);
            }
        }
    }
}
