using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using CrabSenseKiosk.DTOs;
using CrabSenseKiosk.Services;
using CrabSenseKiosk.Services.Rail;
using CrabSenseKiosk.Services.WaterBench;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PureHDF;
using Xunit;

namespace CrabSenseKiosk.Tests;

public sealed class Hdf5ArchiveJournalTests
{
    [Fact]
    public async Task Stores_rail_and_raw_diagnostic_samples_and_persists_relay_change_detection()
    {
        var root = Directory.CreateTempSubdirectory();
        var dbPath = Path.Combine(root.FullName, "kiosk.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Kiosk:DataPath"] = dbPath }).Build();
        var options = Options.Create(new EdgeGatewayOptions { KioskSecret = "test-key" });
        var kioskId = Guid.NewGuid();
        var policy = new Hdf5ArchiveJournal.Policy(kioskId, Guid.NewGuid(), true, true, false, 60, 8, 7,
            IncludeWaterBench: true);
        var now = DateTimeOffset.UtcNow;
        var time = now.AddHours(-2).ToUnixTimeMilliseconds() / 3_600_000 * 3_600_000 + 900_000;
        try
        {
            var journal = new Hdf5ArchiveJournal(configuration, options);
            await journal.SetPolicyAsync(policy, default);
            var outbox = new TelemetryOutbox(configuration, journal);
            var snapshot = new TelemetrySnapshot("Rail-Profile", "aa:aa:aa:aa:aa:aa", null,
                DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime,
                [new() { SensorCode = "m1", Unit = "run", Value = 1, Pin = 1 }]);
            await outbox.EnqueueAsync(snapshot);
            await outbox.EnqueueAsync(snapshot, isRail: true);
            var relayOff = new Hdf5ArchiveJournal.Sample(time, "relay", "relay-board", "relay.1", 0, "state", 1, "baseline");
            await journal.StageControllerObservationsAsync([relayOff], default);
            var reopened = new Hdf5ArchiveJournal(configuration, options);
            await reopened.StageControllerObservationsAsync([relayOff with { EventId = "unchanged" }], default);
            await reopened.StageControllerObservationsAsync([relayOff with { EventId = "switch", Value = 1 }], default);
            await reopened.StageControllerObservationsAsync([relayOff with { EventId = "unchanged-again", Value = 1 }], default);

            var observedAt = DateTimeOffset.FromUnixTimeMilliseconds(time);
            using var recorder = new Hdf5ControllerArchive(reopened, NullLogger<Hdf5ControllerArchive>.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await recorder.StartAsync(timeout.Token);
            try
            {
                recorder.ObserveRail("Rail-Profile", new BoardRail("moving", true, 125.5m, 20,
                    "cmd-1", "rejected", "Lỗi hành trình", true), observedAt);
                recorder.ObserveRail("Unhomed-Rail", new BoardRail("idle", false, 999, 999, null, null, null, true), observedAt);
                recorder.RecordWaterBenchDiagnostic(new(1, kioskId, "bench", 1, 1, 250, observedAt,
                    1450, null, null, null, false));
                while ((await reopened.GetStatusAsync(kioskId, timeout.Token)).QueuedSamples < 21)
                    await Task.Delay(10, timeout.Token);
            }
            finally { await recorder.StopAsync(default); }

            var job = Assert.IsType<Hdf5ArchiveJournal.Job>(await reopened.PrepareAsync(policy, now, default));
            var samples = await reopened.SamplesAsync(job.Id, default);
            Assert.Equal(21, samples.Count);
            Assert.Equal(1, Assert.Single(samples.Where(x => x.SensorCode == "m1")).Value);
            Assert.Equal(125.5, Assert.Single(samples.Where(x => x.SensorCode == "rail.position.x")).Value);
            Assert.DoesNotContain(samples, x => x.DeviceCode == "Unhomed-Rail" && x.SensorCode.StartsWith("rail.position."));
            Assert.Equal("Lỗi hành trình", Assert.Single(samples.Where(x => x.DeviceCode == "Rail-Profile" &&
                x.SensorCode == "rail.board_fault")).Detail);
            Assert.Equal("cmd-1", Assert.Single(samples.Where(x => x.SensorCode == "rail.command.id")).Detail);
            Assert.Equal("rejected", Assert.Single(samples.Where(x => x.SensorCode == "rail.command.result")).Detail);
            var diagnostic = Assert.Single(samples.Where(x => x.SensorCode == "diagnostic.ph_pin_mv"));
            Assert.Equal("mV", diagnostic.Unit);
            Assert.Equal(time - 250, diagnostic.TimeMs);
            Assert.Equal(0, Assert.Single(samples.Where(x => x.SensorCode == "diagnostic.calibrated")).Value);
            Assert.Equal(250, Assert.Single(samples.Where(x => x.SensorCode == "diagnostic.age_ms")).Value);
            Assert.Equal("switch", Assert.Single(samples.Where(x => x.Source == "relay")).EventId);
            var archive = Path.Combine(root.FullName, "controller.h5");
            Hdf5ArchiveWorker.Write(archive, samples);
            using var file = H5File.OpenRead(archive);
            Assert.Equal(2, file.Dataset("schema_version").Read<int>());
            Assert.Equal((ulong)samples.Count, file.Group("measurements").Dataset("detail").Space.Dimensions[0]);
        }
        finally
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            SqliteConnection.ClearPool(db);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Compressed_upload_clears_samples_only_after_a_matching_storage_receipt()
    {
        var root = Directory.CreateTempSubdirectory();
        var dbPath = Path.Combine(root.FullName, "kiosk.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Kiosk:DataPath"] = dbPath }).Build();
        var options = Options.Create(new EdgeGatewayOptions { KioskSecret = "test-key" });
        var kioskId = Guid.NewGuid();
        var policy = new Hdf5ArchiveJournal.Policy(kioskId, Guid.NewGuid(), true, true, true, 60, 8, 7);
        var now = DateTimeOffset.UtcNow;
        try
        {
            var journal = new Hdf5ArchiveJournal(configuration, options);
            await journal.SetPolicyAsync(policy, default);
            await journal.StageEdgeV2Async(new(now.AddHours(-2).ToUnixTimeMilliseconds(),
                "edge-v2", "sensor-board", "temperature", 27.5, "°C", -1, "event"), default);
            var job = Assert.IsType<Hdf5ArchiveJournal.Job>(await journal.PrepareAsync(policy, now, default));
            var reopened = new Hdf5ArchiveJournal(configuration, options);
            var worker = new Hdf5ArchiveWorker(reopened, null!, options, NullLogger<Hdf5ArchiveWorker>.Instance,
                Options.Create(new WaterBenchOptions()), null!);
            using var handler = new UploadHandler(job.Id);
            using var http = new HttpClient(handler);
            var endpoint = new Uri("https://example.test/api/kiosk-archives/edge/");

            await Assert.ThrowsAsync<HttpRequestException>(() => worker.UploadAsync(http, endpoint, "test-key", job, default));
            Assert.Single(await reopened.SamplesAsync(job.Id, default));
            Assert.False(await worker.UploadAsync(http, endpoint, "test-key", job, default));
            Assert.Single(await reopened.SamplesAsync(job.Id, default));
            Assert.True(await worker.UploadAsync(http, endpoint, "test-key", job, default));
            Assert.Empty(await reopened.SamplesAsync(job.Id, default));
            Assert.Null(await reopened.PendingUploadAsync(policy, default));
            var file = Path.Combine(reopened.DirectoryPath, job.Id + ".h5");
            Assert.Equal(handler.Checksum, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant());
        }
        finally
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            SqliteConnection.ClearPool(db);
            root.Delete(recursive: true);
        }
    }

    private sealed class UploadHandler(string id) : HttpMessageHandler
    {
        private int _attempt;
        public string Checksum { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith($"/files/{id}/samples", request.RequestUri!.AbsolutePath);
            Assert.Equal("application/gzip", request.Content!.Headers.ContentType?.MediaType);
            Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("X-Kiosk-Key")));
            Checksum = Assert.Single(request.Headers.GetValues("X-Hdf5-Sha256"));
            await using var stream = await request.Content.ReadAsStreamAsync(ct);
            await using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
            using var payload = await JsonDocument.ParseAsync(gzip, cancellationToken: ct);
            var sample = Assert.Single(payload.RootElement.EnumerateArray());
            Assert.Equal("event", sample.GetProperty("eventId").GetString());
            Assert.Equal(27.5, sample.GetProperty("value").GetDouble());
            if (++_attempt == 1)
                return new(HttpStatusCode.ServiceUnavailable);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { success = true, data = new
                {
                    fileId = Guid.Parse(id), sha256 = _attempt == 2 ? new string('0', 64) : Checksum
                } })
            };
        }
    }

    [Fact]
    public async Task Reports_directory_failure_and_acknowledges_only_after_it_can_write()
    {
        var root = Directory.CreateTempSubdirectory();
        var dbPath = Path.Combine(root.FullName, "kiosk.db");
        var archivePath = Path.Combine(root.FullName, "archive");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kiosk:DataPath"] = dbPath, ["Kiosk:Hdf5Directory"] = archivePath
        }).Build();
        var options = Options.Create(new EdgeGatewayOptions { KioskSecret = "test-key" });
        var kioskId = Guid.NewGuid();
        var version = Guid.NewGuid();
        try
        {
            var journal = new Hdf5ArchiveJournal(configuration, options);
            var worker = new Hdf5ArchiveWorker(journal, null!, options,
                NullLogger<Hdf5ArchiveWorker>.Instance, Options.Create(new WaterBenchOptions()), null!);
            using var handler = new PolicyHandler(kioskId, version);
            using var http = new HttpClient(handler);
            var endpoint = new Uri("https://example.test/api/kiosk-archives/edge/");
            File.WriteAllText(archivePath, "path already occupied");
            await worker.RefreshPolicyAsync(http, endpoint, "test-key", default);

            Assert.EndsWith("/apply-failure", handler.ReportPath);
            Assert.Contains("archive-directory", handler.ReportBody);
            Assert.Contains(version.ToString(), handler.ReportBody);
            Assert.Null(await journal.GetPolicyAsync(default));

            File.Delete(archivePath);
            await worker.RefreshPolicyAsync(http, endpoint, "test-key", default);
            Assert.EndsWith("/applied", handler.ReportPath);
            Assert.Equal(version, (await journal.GetPolicyAsync(default))?.Version);
            Assert.Empty(Directory.EnumerateFiles(archivePath));
        }
        finally
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            SqliteConnection.ClearPool(db);
            root.Delete(recursive: true);
        }
    }

    private sealed class PolicyHandler(Guid kioskId, Guid version) : HttpMessageHandler
    {
        public string ReportPath { get; private set; } = "";
        public string ReportBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return new(System.Net.HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { success = true, data = new
                    {
                        kioskId, version, enabled = true, includeSensors = true, includeUps = false,
                        includeWaterBench = false, intervalMinutes = 60, maxFileMiB = 8, keepLocalDays = 7
                    } })
                };
            ReportPath = request.RequestUri!.AbsolutePath;
            ReportBody = await request.Content!.ReadAsStringAsync(ct);
            return new(System.Net.HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task WaterBench_evidence_is_imported_once_across_restarts_and_edge_v2_keeps_its_event_id()
    {
        var root = Directory.CreateTempSubdirectory();
        var dbPath = Path.Combine(root.FullName, "kiosk.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Kiosk:DataPath"] = dbPath }).Build();
        var options = Options.Create(new EdgeGatewayOptions { KioskSecret = "test-key" });
        var kioskId = Guid.NewGuid();
        var policy = new Hdf5ArchiveJournal.Policy(kioskId, Guid.NewGuid(), true, true, false, 60, 8, 7);
        var now = new DateTimeOffset(2026, 12, 16, 14, 0, 0, TimeSpan.Zero);
        var timestamp = now.AddHours(-2).ToUnixTimeMilliseconds();
        var evidence = Guid.NewGuid();
        Hdf5ArchiveJournal.Sample[] water =
        [
            new(timestamp, "waterbench", "station", "nh3.sample.ph", 7.4, "pH", -1, evidence.ToString("D")),
            new(timestamp, "waterbench", "station", "nh3.sample.temperature", 27, "°C", -1, evidence.ToString("D"))
        ];
        try
        {
            var journal = new Hdf5ArchiveJournal(configuration, options);
            await journal.SetPolicyAsync(policy, default);
            await journal.StageWaterBenchAsync(kioskId, evidence, water, default);
            Assert.Empty(await journal.WaterBenchEventsAsync(kioskId, default));

            policy = policy with { IncludeWaterBench = true };
            await journal.SetPolicyAsync(policy, default);
            await journal.StageWaterBenchAsync(kioskId, evidence, water, default);
            var reopened = new Hdf5ArchiveJournal(configuration, options);
            await reopened.StageWaterBenchAsync(kioskId, evidence, water, default);
            await reopened.StageEdgeV2Async(new(timestamp, "edge-v2", "edge", "pH", 7.5, "pH", -1, "live-event"), default);

            Assert.Equal(evidence, Assert.Single(await reopened.WaterBenchEventsAsync(kioskId, default)));
            var job = Assert.IsType<Hdf5ArchiveJournal.Job>(await reopened.PrepareAsync(policy, now, default));
            Assert.Empty(await reopened.WaterBenchEventsAsync(kioskId, default, [Guid.NewGuid()]));
            await reopened.DeferAsync(job.Id, default);
            await reopened.DeferAsync(job.Id, default);
            var retryTime = DateTimeOffset.UtcNow;
            Assert.Null(await reopened.PrepareAsync(policy, retryTime.AddSeconds(70), default));
            Assert.Equal(job.Id, (await reopened.PrepareAsync(policy, retryTime.AddMinutes(3), default))?.Id);
            var rows = await reopened.SamplesAsync(job.Id, default);
            Assert.Equal(water.AsEnumerable(), rows.Where(x => x.Source == "waterbench"));
            Assert.Equal("live-event", Assert.Single(rows.Where(x => x.Source == "edge-v2")).EventId);
            await Hdf5ArchiveWorker.SealAsync(reopened, job, default);
            var filePath = Path.Combine(reopened.DirectoryPath, job.Id + ".h5");
            var expected = await File.ReadAllBytesAsync(filePath);
            await File.WriteAllBytesAsync(filePath, [1, 2], default);
            var pending = Assert.IsType<Hdf5ArchiveJournal.Job>(await reopened.PendingUploadAsync(policy, default));
            await Hdf5ArchiveWorker.SealAsync(reopened, pending, default);
            Assert.Equal(expected, await File.ReadAllBytesAsync(filePath));
            Assert.Equal(rows.Count, (await reopened.SamplesAsync(job.Id, default)).Count);
            File.Delete(filePath);
            Directory.Delete(reopened.DirectoryPath);
        }
        finally
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            SqliteConnection.ClearPool(db);
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    [Fact]
    public async Task Offline_samples_survive_restart_and_unconfirmed_files_do_not_block_sealing()
    {
        var root = Directory.CreateTempSubdirectory();
        var dbPath = Path.Combine(root.FullName, "kiosk.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Kiosk:DataPath"] = dbPath }).Build();
        var options = Options.Create(new EdgeGatewayOptions { KioskSecret = "test-key" });
        var kioskId = Guid.NewGuid();
        var policy = new Hdf5ArchiveJournal.Policy(kioskId, Guid.NewGuid(), true, true, true, 60, 8, 7);
        var now = new DateTimeOffset(2026, 12, 16, 14, 0, 0, TimeSpan.Zero);
        var path = Path.Combine(root.FullName, "controller.h5");
        try
        {
            var journal = new Hdf5ArchiveJournal(configuration, options);
            await journal.SetPolicyAsync(policy, default);
            var outbox = new TelemetryOutbox(configuration, journal);
            await outbox.EnqueueAsync(new("Controller-1", "ignored", null, now.AddHours(-2).UtcDateTime,
                [new() { Pin = 1, SensorCode = "pH", Value = 7.6, Unit = "pH" }]));
            await outbox.EnqueueAsync(new("UPS-1", "ignored", null, now.AddMinutes(1).UtcDateTime,
                [new() { Pin = 1, SensorCode = "charge", Value = 98, Unit = "%" }]), isUps: true);

            var reopened = new Hdf5ArchiveJournal(configuration, options);
            Assert.Equal(policy, await reopened.GetPolicyAsync(default));
            var first = Assert.IsType<Hdf5ArchiveJournal.Job>(await reopened.PrepareAsync(policy, now, default));
            var samples = await reopened.SamplesAsync(first.Id, default);
            Assert.Equal("sensor", Assert.Single(samples).Source);
            Hdf5ArchiveWorker.Write(path, samples);
            using (var file = H5File.OpenRead(path))
            {
                Assert.Equal(1, file.Dataset("schema_version").Read<int>());
                Assert.Equal(7.6, Assert.Single(file.Group("measurements").Dataset("value").Read<double[]>()));
            }
            await reopened.SealAsync(first.Id, default);
            Assert.Null(await reopened.PrepareAsync(policy, now, default));
            var testId = Guid.NewGuid();
            var next = Assert.IsType<Hdf5ArchiveJournal.Job>(
                await reopened.PrepareAsync(policy with { TestFileId = testId }, now, default));
            Assert.Equal(testId.ToString("N"), next.Id);
            Assert.Equal("ups", Assert.Single(await reopened.SamplesAsync(next.Id, default)).Source);
            Assert.Equal(first.Id, (await reopened.PendingUploadAsync(policy, default))?.Id);
            await reopened.ConfirmAsync(first.Id, default);
            Assert.Empty(await reopened.SamplesAsync(first.Id, default));
            Assert.Single(await reopened.SamplesAsync(next.Id, default));
        }
        finally
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            SqliteConnection.ClearPool(db);
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }
}
