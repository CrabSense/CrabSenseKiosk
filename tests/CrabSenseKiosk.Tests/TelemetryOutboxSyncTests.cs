using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CrabSenseKiosk.DTOs;
using CrabSenseKiosk.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CrabSenseKiosk.Tests;

public sealed class TelemetryOutboxSyncTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Partial_confirmation_removes_only_saved_readings_and_preserves_the_retry_id()
    {
        var outbox = Open();
        await outbox.EnqueueAsync(new("controller-1", "test-mac", null, DateTime.UtcNow,
            [new() { Pin = 1, SensorCode = "ph", Value = 7.8 }, new() { Pin = 2, SensorCode = "meter_c", Value = 28 }]));
        await outbox.EnqueueAsync(new("controller-2", "test-mac-2", null, DateTime.UtcNow,
            [new() { Pin = 1, SensorCode = "do", Value = 5.9 }]));
        var pending = await outbox.PendingAsync(10);
        var meterKey = pending[0].Readings[1].Key;
        using var firstClient = new HttpClient(new FakeBackend(samples =>
        {
            Assert.Single(samples.Select(sample => sample.DeviceCode).Distinct());
            return Receipt(samples.Select(sample => Result(sample, sample.SensorCode != "meter_c")).ToArray());
        }));

        await Worker(outbox, firstClient).SyncTelemetryAsync("https://cloud.example", default);

        var reopened = Open();
        var remaining = Assert.Single((await reopened.PendingAsync(10)));
        Assert.Equal(meterKey, Assert.Single(remaining.Readings).Key);
        using var retryClient = new HttpClient(new FakeBackend(samples =>
        {
            var meter = Assert.Single(samples);
            Assert.Equal(meterKey.EventId, meter.EventId);
            Assert.Equal(meterKey.SensorCode, meter.SensorCode);
            return Receipt(Result(meter, true));
        }));
        await Worker(reopened, retryClient).SyncTelemetryAsync("https://cloud.example", default);
        Assert.Empty(await reopened.PendingAsync(10));
    }

    [Fact]
    public async Task Http_success_without_matching_unambiguous_receipts_keeps_the_samples()
    {
        var outbox = Open();
        await outbox.EnqueueAsync(new("controller-1", "test-mac", null, DateTime.UtcNow,
            [new() { Pin = 1, SensorCode = "ph", Value = 7.8 }]));
        using var client = new HttpClient(new FakeBackend(samples =>
        {
            var sample = Assert.Single(samples);
            return Receipt(Result(sample, true), Result(sample, false),
                Result(sample with { EventId = "another-event" }, true));
        }));
        await Worker(outbox, client).SyncTelemetryAsync("https://cloud.example", default);
        Assert.Single(Assert.Single(await outbox.PendingAsync(10)).Readings);
    }

    [Fact]
    public async Task Failed_reading_stays_queued_while_later_samples_get_a_chance()
    {
        var outbox = Open();
        await outbox.EnqueueAsync(new("controller-1", "test-mac", null, DateTime.UtcNow,
            [new() { Pin = 1, SensorCode = "ph", Value = 7.8 }, new() { Pin = 1, SensorCode = "ph", Value = 8 }]));
        var original = Assert.Single(await outbox.PendingAsync(10));
        Assert.NotEqual(original.Readings[0].Key, original.Readings[1].Key);
        var requests = 0;
        using var client = new HttpClient(new FakeBackend(samples =>
        {
            requests++;
            if (requests == 1)
            {
                Assert.Equal(2, samples.Length);
                return Receipt(samples.Select(sample => Result(sample, false)).ToArray());
            }
            return Receipt(Result(Assert.Single(samples), true));
        }));
        await Worker(outbox, client).SyncTelemetryAsync("https://cloud.example", default);
        var remaining = Assert.Single(Assert.Single(await outbox.PendingAsync(10)).Readings);
        Assert.Equal(original.Readings[0].Key, remaining.Key);
        Assert.Equal(2, requests);
    }

    private TelemetryOutbox Open() => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Kiosk:DataPath"] = Path.Combine(_directory, "kiosk.db") }).Build());

    [Fact]
    public async Task Approved_device_telemetry_uses_its_own_key_without_persisting_it()
    {
        const string code = "CrabSense-A518";
        var key = new string('a', 64);
        var credentials = new DeviceCredentialCache();
        Assert.True(credentials.Remember(code, key));
        var outbox = Open();
        await outbox.EnqueueAsync(new(code, "test-mac", null, DateTime.UtcNow,
            [new() { Pin = 1, SensorCode = "float_1", Value = 1 }]));
        using var client = new HttpClient(new FakeBackend(samples =>
        {
            var sample = Assert.Single(samples);
            Assert.Equal("CrabSense-A518_float_1", sample.SensorCode);
            return Receipt(Result(sample, true));
        }, request =>
        {
            Assert.Equal(key, request.Headers.GetValues("X-Device-Key").Single());
            Assert.False(request.Headers.Contains("X-Edge-Key"));
        }));
        await Worker(outbox, client, credentials).SyncTelemetryAsync("https://cloud.example", default);
        Assert.Empty(await outbox.PendingAsync(10));
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_directory, "kiosk.db") }.ToString());
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM telemetry_outbox WHERE payload LIKE $key";
        cmd.Parameters.AddWithValue("$key", $"%{key}%");
        Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Ras_controller_scopes_float_and_meter_codes_to_authenticated_device()
    {
        const string code = "CTRL-303E2E3A-36F3-477A-BBF8-139677B2B8FE";
        var credentials = new DeviceCredentialCache();
        Assert.True(credentials.Remember(code, new string('b', 64)));
        var outbox = Open();
        await outbox.EnqueueAsync(new(code, "test-mac", null, DateTime.UtcNow,
            [new() { Pin = 13, SensorCode = "float_1", Value = 1 },
             new() { Pin = 33, SensorCode = "meter_v", Value = 231.7 }]));
        var seen = new HashSet<string>();
        using var client = new HttpClient(new FakeBackend(samples =>
        {
            foreach (var sample in samples) seen.Add(sample.SensorCode);
            return Receipt(samples.Select(sample => Result(sample, true)).ToArray());
        }));
        await Worker(outbox, client, credentials).SyncTelemetryAsync("https://cloud.example", default);
        Assert.Contains($"{code}_float_1", seen);
        Assert.Contains($"{code}_meter_v", seen);
        Assert.Empty(await outbox.PendingAsync(10));
    }

    private static EdgeCommandWorker Worker(TelemetryOutbox outbox, HttpClient client,
        DeviceCredentialCache? credentials = null) => new(
        new TelemetryService(), new Factory(client), Options.Create(new EdgeGatewayOptions()),
        new ControllerRegistry(), outbox, NullLogger<EdgeCommandWorker>.Instance,
        credentials ?? new DeviceCredentialCache());

    private static object Result(FakeSample sample, bool success) =>
        new { sample.EventId, sample.SensorCode, success };

    private static HttpResponseMessage Receipt(params object[] results) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { success = true, data = results })
    };

    private sealed record FakeSample(string DeviceCode, string SensorCode, string EventId);

    private sealed class FakeBackend(Func<FakeSample[], HttpResponseMessage> respond,
        Action<HttpRequestMessage>? inspect = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/iot/sensor-data/batch", request.RequestUri!.AbsolutePath);
            inspect?.Invoke(request);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            return respond(body.GetProperty("measurements").Deserialize<FakeSample[]>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        }
    }

    private sealed class Factory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory))
            return;

        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "kiosk.db") }.ToString());
        SqliteConnection.ClearPool(connection);
        foreach (var path in Directory.EnumerateFiles(_directory))
            File.Delete(path);
        Directory.Delete(_directory);
    }
}
