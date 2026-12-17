using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrabSenseKiosk.DTOs;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace CrabSenseKiosk.Services;

public sealed class Hdf5ArchiveJournal
{
    internal sealed record Policy(Guid KioskId, Guid Version, bool Enabled, bool IncludeSensors,
        bool IncludeUps, int IntervalMinutes, int MaxFileMiB, int KeepLocalDays, Guid? TestFileId = null,
        bool IncludeWaterBench = false);
    internal sealed record Sample(long TimeMs, string Source, string DeviceCode,
        string SensorCode, double Value, string Unit, int Pin, string EventId, string? Detail = null);
    internal sealed record Job(string Id, int MaxFileMiB, bool Sealed);
    internal sealed record Status(int PendingFiles, long QueuedSamples, long? LocalFreeBytes,
        DateTimeOffset? OldestSampleAt, DateTimeOffset? LastUploadAt);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connection;
    private readonly string _credentialFingerprint;
    internal string DirectoryPath { get; }

    public Hdf5ArchiveJournal(IConfiguration configuration, IOptions<EdgeGatewayOptions> options)
    {
        var path = Path.GetFullPath(configuration["Kiosk:DataPath"] ?? "data/kiosk.db");
        var root = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(root);
        DirectoryPath = Path.GetFullPath(configuration["Kiosk:Hdf5Directory"] ?? Path.Combine(root, "hdf5"));
        _connection = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        _credentialFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.KioskSecret?.Trim() ?? "")));
        using var db = Open();
        using var schema = db.CreateCommand();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS hdf5_policy (fingerprint TEXT PRIMARY KEY, payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS hdf5_samples (
                id INTEGER PRIMARY KEY, kiosk TEXT NOT NULL, window_end INTEGER NOT NULL,
                limit_mib INTEGER NOT NULL, job TEXT NULL, payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_hdf5_samples ON hdf5_samples(kiosk, job, window_end, id);
            CREATE TABLE IF NOT EXISTS hdf5_jobs (
                id TEXT PRIMARY KEY, kiosk TEXT NOT NULL, limit_mib INTEGER NOT NULL,
                sealed INTEGER NOT NULL DEFAULT 0, uploaded_at INTEGER NULL, retry_at INTEGER NULL);
            CREATE INDEX IF NOT EXISTS ix_hdf5_jobs ON hdf5_jobs(kiosk, uploaded_at);
            CREATE TABLE IF NOT EXISTS hdf5_failures (
                id TEXT PRIMARY KEY, attempts INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS hdf5_waterbench_events (
                kiosk TEXT NOT NULL, event_id TEXT NOT NULL, PRIMARY KEY(kiosk, event_id));
            CREATE TABLE IF NOT EXISTS hdf5_relay_state (
                kiosk TEXT NOT NULL, device TEXT COLLATE NOCASE NOT NULL, pin INTEGER NOT NULL, value INTEGER NOT NULL,
                PRIMARY KEY(kiosk, device, pin));
            """;
        schema.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        db.Open();
        return db;
    }

    internal async Task<Policy?> GetPolicyAsync(CancellationToken ct)
    {
        await using var db = Open();
        return await ReadPolicyAsync(db, null, ct);
    }

    private async Task<Policy?> ReadPolicyAsync(SqliteConnection db, SqliteTransaction? tx, CancellationToken ct)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT payload FROM hdf5_policy WHERE fingerprint = $fingerprint;";
        command.Parameters.AddWithValue("$fingerprint", _credentialFingerprint);
        var payload = await command.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<Policy>(payload, Json);
    }

    internal async Task SetPolicyAsync(Policy policy, CancellationToken ct)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO hdf5_policy(fingerprint, payload) VALUES ($fingerprint, $payload)
            ON CONFLICT(fingerprint) DO UPDATE SET payload = excluded.payload;
            """;
        command.Parameters.AddWithValue("$fingerprint", _credentialFingerprint);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(policy, Json));
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task StageAsync(SqliteConnection db, SqliteTransaction tx, TelemetrySnapshot snapshot,
        string eventId, bool isUps, CancellationToken ct, bool isRail = false)
    {
        var policy = await ReadPolicyAsync(db, tx, ct);
        if (policy is not { Enabled: true } || (isUps ? !policy.IncludeUps : !policy.IncludeSensors))
            return;

        var time = new DateTimeOffset(snapshot.ReceivedAt.ToUniversalTime()).ToUnixTimeMilliseconds();
        var samples = snapshot.Readings.Select((r, index) => (Reading: r, Index: index,
                Motor: string.Equals(r.Unit, "run", StringComparison.OrdinalIgnoreCase)))
            .Where(item => !item.Motor || (isRail && item.Reading.SensorCode is "m1" or "m2" or "m3"))
            .Select(item => new Sample(time, item.Motor ? "rail" : isUps ? "ups" : "sensor", snapshot.DeviceCode,
                string.IsNullOrWhiteSpace(item.Reading.SensorCode) ? $"float_{item.Reading.Pin}" : item.Reading.SensorCode.Trim(),
                item.Reading.Value, item.Reading.Unit ?? "", item.Reading.Pin, $"{eventId}-{item.Index}"));
        await InsertSamplesAsync(db, tx, policy, time, samples, ct);
    }

    internal async Task StageEdgeV2Async(Sample sample, CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = db.BeginTransaction();
        if (await ReadPolicyAsync(db, tx, ct) is { Enabled: true, IncludeSensors: true } policy)
            await InsertSamplesAsync(db, tx, policy, sample.TimeMs, [sample], ct);
        await tx.CommitAsync(ct);
    }

    internal async Task StageControllerObservationsAsync(IReadOnlyList<Sample> samples, CancellationToken ct)
    {
        if (samples.Count == 0)
            return;
        await using var db = Open();
        await using var tx = db.BeginTransaction();
        var policy = await ReadPolicyAsync(db, tx, ct);
        if (policy is null)
            return;

        var source = samples[0].Source;
        if (source == "relay")
        {
            var changes = await RelayChangesAsync(db, tx, policy.KioskId, samples, ct);
            if (policy.Enabled && policy.IncludeSensors && changes.Count > 0)
                await InsertSamplesAsync(db, tx, policy, samples[0].TimeMs, changes, ct);
        }
        else if (policy.Enabled && (source == "rail" && policy.IncludeSensors
            || source == "waterbench-diagnostic" && policy.IncludeWaterBench))
        {
            await InsertSamplesAsync(db, tx, policy, samples[0].TimeMs, samples, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<List<Sample>> RelayChangesAsync(SqliteConnection db, SqliteTransaction tx,
        Guid kioskId, IReadOnlyList<Sample> samples, CancellationToken ct)
    {
        var changes = new List<Sample>();
        foreach (var sample in samples)
        {
            await using var command = db.CreateCommand();
            command.Transaction = tx;
            command.Parameters.AddWithValue("$kiosk", kioskId.ToString("N"));
            command.Parameters.AddWithValue("$device", sample.DeviceCode);
            command.Parameters.AddWithValue("$pin", sample.Pin);
            command.CommandText = """
                SELECT value FROM hdf5_relay_state WHERE kiosk = $kiosk AND device = $device AND pin = $pin;
                """;
            var before = (long?)await command.ExecuteScalarAsync(ct);
            var current = (long)sample.Value;
            if (before == current)
                continue;
            command.CommandText = """
                INSERT INTO hdf5_relay_state(kiosk, device, pin, value) VALUES ($kiosk, $device, $pin, $value)
                ON CONFLICT(kiosk, device, pin) DO UPDATE SET value = excluded.value;
                """;
            command.Parameters.AddWithValue("$value", current);
            await command.ExecuteNonQueryAsync(ct);
            if (before.HasValue)
                changes.Add(sample);
        }
        return changes;
    }

    internal async Task<HashSet<Guid>> WaterBenchEventsAsync(Guid kioskId, CancellationToken ct, Guid[]? candidates = null)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT event_id FROM hdf5_waterbench_events WHERE kiosk = $kiosk";
        if (candidates != null)
        {
            command.CommandText += " AND event_id IN (SELECT value FROM json_each($ids))";
            command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(
                candidates.Select(id => id.ToString("N"))));
        }
        command.Parameters.AddWithValue("$kiosk", kioskId.ToString("N"));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var imported = new HashSet<Guid>();
        while (await reader.ReadAsync(ct))
            imported.Add(Guid.ParseExact(reader.GetString(0), "N"));
        return imported;
    }

    internal async Task StageWaterBenchAsync(Guid kioskId, Guid eventId, IReadOnlyList<Sample> samples,
        CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = db.BeginTransaction();
        if (await ReadPolicyAsync(db, tx, ct) is not { Enabled: true, IncludeWaterBench: true } policy
            || policy.KioskId != kioskId)
            return;
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO hdf5_waterbench_events(kiosk, event_id) VALUES ($kiosk, $event)
            ON CONFLICT(kiosk, event_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$kiosk", kioskId.ToString("N"));
        command.Parameters.AddWithValue("$event", eventId.ToString("N"));
        if (await command.ExecuteNonQueryAsync(ct) == 1)
            foreach (var sample in samples)
                await InsertSamplesAsync(db, tx, policy, sample.TimeMs, [sample], ct);
        await tx.CommitAsync(ct);
    }

    private static async Task InsertSamplesAsync(SqliteConnection db, SqliteTransaction tx, Policy policy,
        long time, IEnumerable<Sample> samples, CancellationToken ct)
    {
        var interval = policy.IntervalMinutes * 60_000L;
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO hdf5_samples(kiosk, window_end, limit_mib, payload)
            SELECT $kiosk, $window, $limit, value FROM json_each($samples);
            """;
        command.Parameters.AddWithValue("$kiosk", policy.KioskId.ToString("N"));
        command.Parameters.AddWithValue("$window", (time / interval + 1) * interval);
        command.Parameters.AddWithValue("$limit", policy.MaxFileMiB);
        command.Parameters.AddWithValue("$samples", JsonSerializer.Serialize(samples, Json));
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task<Job?> PrepareAsync(Policy policy, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = db.BeginTransaction();
        var kiosk = policy.KioskId.ToString("N");
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$kiosk", kiosk);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        command.CommandText = """
            SELECT id, limit_mib, sealed FROM hdf5_jobs
            WHERE kiosk = $kiosk AND sealed = 0 AND (retry_at IS NULL OR retry_at <= $now) ORDER BY rowid LIMIT 1;
            """;
        await using (var result = await command.ExecuteReaderAsync(ct))
        {
            if (await result.ReadAsync(ct))
                return new(result.GetString(0), result.GetInt32(1), result.GetBoolean(2));
        }

        var testId = policy.Enabled ? policy.TestFileId?.ToString("N") : null;
        if (testId is not null)
        {
            command.Parameters.AddWithValue("$test", testId);
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM hdf5_jobs WHERE id = $test AND kiosk = $kiosk);";
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 0)
                testId = null;
        }
        command.Parameters.AddWithValue("$force", testId is not null);
        command.CommandText = """
            SELECT window_end, limit_mib FROM hdf5_samples
            WHERE job IS NULL AND kiosk = $kiosk
            GROUP BY window_end, limit_mib
            HAVING $force OR window_end <= $now OR COUNT(*) >= MIN(5000, limit_mib * 1024)
            ORDER BY window_end, MIN(id) LIMIT 1;
            """;
        long window;
        int limit;
        await using (var result = await command.ExecuteReaderAsync(ct))
        {
            if (!await result.ReadAsync(ct))
                return null;
            window = result.GetInt64(0);
            limit = result.GetInt32(1);
        }

        var id = testId ?? Guid.NewGuid().ToString("N");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$window", window);
        command.Parameters.AddWithValue("$limit", limit);
        // Text columns have bounded width; this leaves room for HDF5 metadata.
        command.Parameters.AddWithValue("$rows", Math.Min(5000, limit * 1024));
        command.CommandText = """
            INSERT INTO hdf5_jobs(id, kiosk, limit_mib) VALUES ($id, $kiosk, $limit);
            UPDATE hdf5_samples SET job = $id WHERE id IN (
                SELECT id FROM hdf5_samples WHERE job IS NULL AND kiosk = $kiosk
                    AND window_end = $window AND limit_mib = $limit ORDER BY id LIMIT $rows);
            """;
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return new(id, limit, false);
    }

    internal async Task<IReadOnlyList<Sample>> SamplesAsync(string id, CancellationToken ct)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT payload FROM hdf5_samples WHERE job = $id ORDER BY id;";
        command.Parameters.AddWithValue("$id", id);
        await using var result = await command.ExecuteReaderAsync(ct);
        var samples = new List<Sample>();
        while (await result.ReadAsync(ct))
            samples.Add(JsonSerializer.Deserialize<Sample>(result.GetString(0), Json)
                ?? throw new InvalidDataException("Mẫu HDF5 trên đĩa không hợp lệ."));
        return samples;
    }

    internal async Task<Job?> PendingUploadAsync(Policy policy, CancellationToken ct)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT id, limit_mib FROM hdf5_jobs WHERE kiosk = $kiosk AND sealed = 1
                AND uploaded_at IS NULL AND (retry_at IS NULL OR retry_at <= $now) ORDER BY rowid LIMIT 1;
            """;
        command.Parameters.AddWithValue("$kiosk", policy.KioskId.ToString("N"));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await using var result = await command.ExecuteReaderAsync(ct);
        return await result.ReadAsync(ct) ? new(result.GetString(0), result.GetInt32(1), true) : null;
    }

    internal async Task<Status> GetStatusAsync(Guid kioskId, CancellationToken ct)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM hdf5_jobs WHERE kiosk = $kiosk AND uploaded_at IS NULL),
                (SELECT COUNT(*) FROM hdf5_samples WHERE kiosk = $kiosk),
                (SELECT MIN(CAST(json_extract(payload, '$.timeMs') AS INTEGER))
                    FROM hdf5_samples WHERE kiosk = $kiosk),
                (SELECT MAX(uploaded_at) FROM hdf5_jobs WHERE kiosk = $kiosk);
            """;
        command.Parameters.AddWithValue("$kiosk", kioskId.ToString("N"));
        await using var result = await command.ExecuteReaderAsync(ct);
        await result.ReadAsync(ct);
        DateTimeOffset? Time(int ordinal) =>
            result.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds(result.GetInt64(ordinal));
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(DirectoryPath)!).AvailableFreeSpace; }
        catch (IOException) { /* Capacity is optional on mounts that cannot report it. */ }
        return new(result.GetInt32(0), result.GetInt64(1), free, Time(2), Time(3));
    }

    internal async Task SplitAsync(string id, int keep, CancellationToken ct)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE hdf5_samples SET job = NULL WHERE id IN (
                SELECT id FROM hdf5_samples WHERE job = $id ORDER BY id LIMIT -1 OFFSET $keep);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$keep", keep);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal Task SealAsync(string id, CancellationToken ct) =>
        UpdateJobAsync(id, "UPDATE hdf5_jobs SET sealed = 1, retry_at = NULL WHERE id = $id;", ct);

    internal Task DeferAsync(string id, CancellationToken ct) =>
        UpdateJobAsync(id, """
            INSERT INTO hdf5_failures(id, attempts)
                SELECT id, 1 FROM hdf5_jobs WHERE id = $id AND uploaded_at IS NULL
                ON CONFLICT(id) DO UPDATE SET attempts = MIN(6, attempts + 1);
            UPDATE hdf5_jobs SET retry_at = $now + 60000 * MIN(30,
                (SELECT 1 << (attempts - 1) FROM hdf5_failures WHERE id = $id))
                WHERE id = $id AND uploaded_at IS NULL;
            """, ct);

    internal Task ConfirmAsync(string id, CancellationToken ct) => UpdateJobAsync(id, """
        UPDATE hdf5_jobs SET uploaded_at = $now WHERE id = $id;
        DELETE FROM hdf5_failures WHERE id = $id;
        DELETE FROM hdf5_samples WHERE job = $id;
        """, ct);

    private async Task UpdateJobAsync(string id, string sql, CancellationToken ct)
    {
        await using var db = Open();
        await using var tx = db.BeginTransaction();
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal async Task CleanupAsync(Policy policy, CancellationToken ct)
    {
        await using var db = Open();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM hdf5_jobs WHERE kiosk = $kiosk AND uploaded_at < $cutoff LIMIT 20;";
        command.Parameters.AddWithValue("$kiosk", policy.KioskId.ToString("N"));
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-policy.KeepLocalDays).ToUnixTimeMilliseconds());
        var files = new List<string>();
        await using (var result = await command.ExecuteReaderAsync(ct))
            while (await result.ReadAsync(ct)) files.Add(result.GetString(0));
        foreach (var id in files)
        {
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            File.Delete(Path.Combine(DirectoryPath, id + ".h5"));
            await UpdateJobAsync(id, "DELETE FROM hdf5_jobs WHERE id = $id AND uploaded_at IS NOT NULL;", ct);
        }
    }
}
