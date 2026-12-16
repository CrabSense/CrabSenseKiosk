using CrabSenseKiosk.DTOs;
using CrabSenseKiosk.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using PureHDF;
using Xunit;

namespace CrabSenseKiosk.Tests;

public sealed class Hdf5ArchiveJournalTests
{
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
