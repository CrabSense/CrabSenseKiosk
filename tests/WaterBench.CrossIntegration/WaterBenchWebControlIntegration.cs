using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CrabSenseBE.Api.Services;
using CrabSenseBE.Infrastructure.Persistence;
using CrabSenseKiosk.Services.WaterBench;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabSenseKiosk.CrossIntegration;

public sealed partial class WaterBenchCrossIntegrationTests
{
    private static readonly Uri ControlEndpoint = new(Origin, "/api/edge/water-bench/control-sync");
    private static AppDbContext ControlDb(string cs) => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(cs, p => p.MigrationsHistoryTable("__EFMigrationsHistory", "be")).Options);

    private static async Task<HttpResponseMessage> WebCommand(HttpClient client, Fixture f,
        WaterBenchOperatorRequest command, Guid? user = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(Origin, $"/api/areas/{f.Area}/water-bench/commands"));
        request.Headers.Add("X-CI-User", (user ?? f.Admin).ToString());
        request.Content = JsonContent.Create(command, options: Json);
        return await client.SendAsync(request);
    }

    private static void IdentifyControlSession(WaterBenchSession session)
    {
        foreach (bool master in new[] { true, false })
        {
            string[] outputs = ["unused-y1", "sample-pump", "no2-drain", "no3-drain", "nh3-drain", "distilled-water-pump", "total-drain", "light"];
            int[] pins = [20, 19, 21, 42, 41, 40, 39, 38];
            var ports = Enumerable.Range(0, master ? 19 : 13).Select(i => new
            {
                portId = master && i < 8 ? outputs[i] : i == 0 ? "reserve-dosing" : "port-" + i,
                direction = "output", channel = i + 1, gpio = master && i < 8 ? pins[i] : 0,
                kind = i switch { 0 => "relay", 1 or 5 => "relay_pump", 7 => "relay_light", _ => "relay_valve" },
                discovery = "declared", remoteControl = false, assigned = i != 0
            });
            session.Feed(master, "INVENTORY " + JsonSerializer.Serialize(new
            {
                schemaVersion = 1, revision = master ? 3 : 2, role = master ? "master" : "slave",
                board = master ? "EITEK-WERS3-8IO-4AI" : "ESP32-S3-N16R8",
                hardwareId = master ? Master : Slave, outputsEnabled = true,
                rs485Enabled = true, cameraSupported = true, ports
            }));
        }
    }

    private static void FreshControlSession(WaterBenchSession session)
    {
        session.Feed(true, "BATCH STATUS " + JsonSerializer.Serialize(new
        { batch_id = "", state = 0, mask = 0, work = 0, owner = 0, started = 0, reacting = 0, imaged = 0, drained = 0 }));
        session.Feed(true, "CLEAN STATUS " + JsonSerializer.Serialize(new
        { step = "idle", dirty_mask = 0, selected_mask = 0, verified_mask = 0, vial = 0, cycle = 0, storage_ok = true, ready_for_assay = true }));
        session.Feed(true, "link=1 local=0 armed=0 slave_state=0 slave_ch=0 cal_mask=0x7f dirty_mask=0 storage_ok=1");
    }

    // Actual farm/edge HTTP controllers, transactions and PostgreSQL locks execute here.
    // Only firmware lines/UART and identity issuance are synthetic; no device is contacted.
    private static async Task VerifyWebControl(HttpClient client, Fixture f, string cs)
    {
        string path = $"/api/areas/{f.Area}/water-bench/control";
        using (var anonymous = await Get(client, path)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        foreach (var user in new[] { f.Manager, f.Staff, f.System, f.Outsider })
        { using var denied = await Get(client, path, user); Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode); }

        string root = Path.Combine(Path.GetTempPath(), "water-bench-control-ci-" + Guid.NewGuid().ToString("N"));
        var options = new WaterBenchOptions
        {
            Enabled = true, EnableSupervisedControl = true, EnableBackendControl = true,
            UseBackendSchedule = true, BackendStationId = f.Station,
            MasterHardwareId = Master, SlaveHardwareId = Slave
        };
        var writes = new List<string>();
        var session = new WaterBenchSession(options, new EvidenceSpool(root, 8 * 1024 * 1024, 1000));
        session.Connected(writes.Add); IdentifyControlSession(session); FreshControlSession(session);
        using var schedule = new BenchSchedule(options, session, root, DateTimeOffset.UtcNow);
        await using (var db = ControlDb(cs))
        {
            var station = await db.WaterBenchStations.AsNoTracking().SingleAsync(x => x.Id == f.Station);
            var targets = JsonSerializer.Deserialize<BackendBenchTarget[]>(station.TargetsJson, Json)!;
            Assert.True(schedule.ApplyBackend(new(f.Station, Master, Slave, 1, false, false, true,
                [], 5, targets, "RAS_RETURN", "UTC+07:00", "kiosk_supervised", false), DateTimeOffset.UtcNow));
        }
        using var journal = new BenchControlJournal(session.ControlDirectory);
        var runner = new BackendBenchControlRunner(session, schedule, journal);
        JsonElement Status() => JsonSerializer.SerializeToElement(session.Snapshot(), Json);
        object ExchangeBody(BenchControlOutcome[]? outcomes = null, DateTimeOffset? observed = null) => new
        {
            stationId = f.Station, configurationVersion = 1,
            connectionId = Status().GetProperty("connection").GetGuid(),
            bootId = Status().GetProperty("gatewayBootId").GetString(),
            observedAt = observed ?? DateTimeOffset.UtcNow, status = Status(),
            schedule = schedule.Snapshot(DateTimeOffset.UtcNow), outcomes = outcomes ?? []
        };
        async Task<JsonElement> Exchange(BenchControlOutcome[]? outcomes = null)
        { using var response = await Post(client, ControlEndpoint, ExchangeBody(outcomes)); return await Data(response); }
        WaterBenchOperatorRequest Command(string action) => new(Guid.NewGuid(), f.Station, 1,
            Status().GetProperty("connection").GetGuid(), Status().GetProperty("gatewayBootId").GetString(),
            action, "Synthetic integration operator", ExpectedBatchId: Status().GetProperty("activeBatch").GetString());
        async Task Queue(WaterBenchOperatorRequest command)
        { using var response = await WebCommand(client, f, command); Assert.Equal(HttpStatusCode.Accepted, response.StatusCode); }
        BackendBenchCommand Claimed(JsonElement data) => Assert.Single(data.GetProperty("commands").EnumerateArray())
            .Deserialize<BackendBenchCommand>(Json)!;
        async Task<string?> State(Guid requestId)
        {
            using var response = await Get(client, path, f.Admin); var view = await Data(response);
            return view.GetProperty("commands").EnumerateArray().Single(x => x.GetProperty("requestId").GetGuid() == requestId)
                .GetProperty("status").GetString();
        }
        try
        {
            using (var badKey = await Post(client, ControlEndpoint, ExchangeBody(), "invalid-key"))
                Assert.Equal(HttpStatusCode.Unauthorized, badKey.StatusCode);
            using (var wrongKiosk = await Post(client, ControlEndpoint, ExchangeBody(), OtherSecret))
                Assert.Equal(HttpStatusCode.NotFound, wrongKiosk.StatusCode);
            await Exchange();
            var recovery = Command("recovery") with { InspectionConfirmed = true };
            foreach (var user in new[] { f.Manager, f.Staff, f.System, f.Outsider })
            { using var denied = await WebCommand(client, f, recovery, user); Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode); }
            using (var stale = await WebCommand(client, f, recovery with { ExpectedConnectionId = Guid.NewGuid() }))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            // Two independent POST scopes race one request ID: exactly one queue row.
            var duplicatePosts = await Task.WhenAll(WebCommand(client, f, recovery), WebCommand(client, f, recovery));
            using (duplicatePosts[0]) using (duplicatePosts[1])
                Assert.Equal(new[] { 200, 202 }, duplicatePosts.Select(r => (int)r.StatusCode).Order().ToArray());
            using (var changed = await WebCommand(client, f, recovery with { Reason = "Changed immutable payload" }))
                Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
            await using (var db = ControlDb(cs))
                Assert.Equal(1, await db.WaterBenchOperatorCommands.CountAsync(x => x.RequestId == recovery.RequestId));

            // Two simultaneous edge polls cannot deliver the same operation twice.
            var snapshot = ExchangeBody();
            var polls = await Task.WhenAll(Post(client, ControlEndpoint, snapshot), Post(client, ControlEndpoint, snapshot));
            BackendBenchCommand delivered;
            using (polls[0]) using (polls[1])
            {
                var a = await Data(polls[0]); var b = await Data(polls[1]);
                Assert.Equal(1, a.GetProperty("commands").GetArrayLength() + b.GetProperty("commands").GetArrayLength());
                delivered = Claimed(a.GetProperty("commands").GetArrayLength() == 1 ? a : b);
            }
            var outcome = runner.Dispatch(delivered, 1); Assert.Equal("accepted", outcome.Status);
            int sent = writes.Count;
            Assert.Equal(outcome, runner.Dispatch(delivered, 1)); Assert.Equal(sent, writes.Count);
            await Exchange([outcome]); Assert.Equal("accepted", await State(recovery.RequestId));
            using (var conflicting = await Post(client, ControlEndpoint,
                       ExchangeBody([new(recovery.RequestId, "rejected", "Contradictory outcome")])))
                Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);

            session.Maintain(); string hello = writes.Last(); Assert.StartsWith("gw hello ", hello);
            session.Feed(true, "GW HELLO " + JsonSerializer.Serialize(new
            { version = 1, nonce = hello["gw hello ".Length..], boot_id = Boot, last_seq = 0, uptime_ms = 100 }));
            FreshControlSession(session); await Exchange();
            Assert.Equal("assay_profiles_required", session.ScheduleReadiness());
            using (var early = await WebCommand(client, f, Command("cleanStart") with { Mask = 7 }))
                Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
            var profile = Command("assayProfile") with { Id = 1, Values = [0, 100, 200, 200, 100, 100] };
            await Queue(profile); var profileDelivery = Claimed(await Exchange());
            var waiting = runner.Dispatch(profileDelivery, 1); Assert.Equal("awaiting_ack", waiting.Status);
            string uart = writes.Last(); Assert.EndsWith("no2 profile 0 100 200 200 100 100", uart);
            uint sequence = uint.Parse(uart.Split(' ')[2]);
            session.Feed(true, "GW ACK " + JsonSerializer.Serialize(new
            { version = 1, boot_id = Boot, request_id = profile.RequestId.ToString("N"), seq = sequence,
                accepted = true, reason = "accepted", uptime_ms = 110, batch_id = "" }));
            var acknowledged = runner.Reconcile(profile.RequestId); Assert.Equal("acknowledged", acknowledged.Status);
            await Exchange([acknowledged]); Assert.Equal("acknowledged", await State(profile.RequestId));
            using (var saved = await Get(client, path + "/pump-profiles", f.Admin))
            {
                var draft = Assert.Single((await Data(saved)).GetProperty("profiles").EnumerateArray());
                Assert.Equal(profile.Values, draft.GetProperty("values").Deserialize<uint[]>());
                Assert.Equal(1, draft.GetProperty("id").GetInt32());
            }
            Assert.Equal(profile.Values, Status().GetProperty("pumpProfiles").GetProperty("assay").GetProperty("1").Deserialize<uint[]>());
            sent = writes.Count; Assert.Equal(acknowledged, runner.Dispatch(profileDelivery, 1)); Assert.Equal(sent, writes.Count);

            Assert.Equal("assay_profiles_required", session.ScheduleReadiness());
            Assert.False(session.TryCommand(new(Guid.NewGuid(), "manual", Mask: 7), out _));
            Assert.Equal(sent, writes.Count);
            for (int vial = 1; vial <= 3; vial++)
            {
                var rinse = Command("cleanProfile") with { Id = vial, Values = [0, 2000, 60000, (uint)vial * 400, 700, 2] };
                await Queue(rinse);
                var delivery = Claimed(await Exchange());
                Assert.Equal("awaiting_ack", runner.Dispatch(delivery, 1).Status);
                var line = writes.Last();
                Assert.EndsWith($"clean profile {vial} 0 2000 60000 {vial * 400} 700 2", line);
                Assert.False(Status().GetProperty("pumpProfiles").GetProperty("clean").TryGetProperty(vial.ToString(), out _));
                session.Feed(true, "GW ACK " + JsonSerializer.Serialize(new
                {
                    version = 1, boot_id = Boot, request_id = rinse.RequestId.ToString("N"),
                    seq = uint.Parse(line.Split(' ')[2]), accepted = true, reason = "accepted",
                    uptime_ms = 110 + vial * 10, batch_id = ""
                }));
                var ack = runner.Reconcile(rinse.RequestId);
                Assert.Equal("acknowledged", ack.Status);
                await Exchange([ack]);
                Assert.Equal(rinse.Values, Status().GetProperty("pumpProfiles").GetProperty("clean")
                    .GetProperty(vial.ToString()).Deserialize<uint[]>());
            }

            // A committed delivery whose HTTP response is lost is reconciled, never reissued.
            var lost = Command("batchStatus"); await Queue(lost); _ = Claimed(await Exchange());
            var afterLoss = await Exchange(); Assert.Empty(afterLoss.GetProperty("commands").EnumerateArray());
            Assert.Contains(lost.RequestId, afterLoss.GetProperty("reconcileRequestIds").EnumerateArray().Select(x => x.GetGuid()));
            var unknown = runner.Reconcile(lost.RequestId); Assert.Equal("unknown_no_replay", unknown.Status);
            sent = writes.Count; await Exchange([unknown]); Assert.Equal(sent, writes.Count);
            Assert.Equal("unknown_no_replay", await State(lost.RequestId));

            var expired = Command("batchStatus"); await Queue(expired);
            await using (var db = ControlDb(cs))
            {
                var row = await db.WaterBenchOperatorCommands.SingleAsync(x => x.RequestId == expired.RequestId);
                row.CreatedAt = DateTime.UtcNow.AddMinutes(-5); row.ExpiresAt = DateTime.UtcNow.AddMinutes(-4);
                await db.SaveChangesAsync();
            }
            Assert.Empty((await Exchange()).GetProperty("commands").EnumerateArray());
            Assert.Equal("expired", await State(expired.RequestId));

            // A fresh transport receipt cannot make a two-minute-old observation actionable.
            using (var oldSnapshot = await Post(client, ControlEndpoint, ExchangeBody(observed: DateTimeOffset.UtcNow.AddSeconds(-60))))
                Assert.Equal(HttpStatusCode.Conflict, oldSnapshot.StatusCode);
            await using (var db = ControlDb(cs))
            {
                var row = await db.WaterBenchControlSnapshots.SingleAsync(x => x.StationId == f.Station);
                row.ObservedAt = DateTime.UtcNow.AddSeconds(-60); row.ReceivedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
            using (var stale = await Get(client, path, f.Admin)) Assert.True((await Data(stale)).GetProperty("stale").GetBoolean());
            using (var blocked = await WebCommand(client, f, Command("batchStatus"))) Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
            await Exchange();

            // Revoking the actor after enqueue prevents dispatch even with a valid edge credential.
            var revoked = Command("batchStatus"); await Queue(revoked);
            await using (var db = ControlDb(cs))
            { var admin = await db.AppUsers.SingleAsync(x => x.Id == f.Admin); admin.IsActive = false; await db.SaveChangesAsync(); }
            try { Assert.Empty((await Exchange()).GetProperty("commands").EnumerateArray()); }
            finally
            {
                await using var db = ControlDb(cs); var admin = await db.AppUsers.SingleAsync(x => x.Id == f.Admin);
                admin.IsActive = true; await db.SaveChangesAsync();
            }
            Assert.Equal("rejected", await State(revoked.RequestId));

            // An earlier confirmation cannot confirm a later operator stage at either boundary.
            session.Feed(true, $"BATCH START {Batch} mode=manual mask=1");
            session.Feed(true, $"BATCH STEP {Batch} 1 confirm_sample; manual confirmation: batch confirm 1");
            await Exchange();
            var confirm = Command("confirm") with
            { Id = 1, ExpectedPromptId = Status().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid() };
            await Queue(confirm);
            session.Feed(true, $"BATCH STEP {Batch} 1 mix1; manual confirmation: batch confirm 1");
            Assert.Empty((await Exchange()).GetProperty("commands").EnumerateArray());
            Assert.Equal("rejected", await State(confirm.RequestId));
            var next = Command("confirm") with
            { Id = 1, ExpectedPromptId = Status().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid() };
            await Queue(next); var inFlight = Claimed(await Exchange());
            session.Feed(true, $"BATCH STEP {Batch} 1 mix2; manual confirmation: batch confirm 1");
            sent = writes.Count; var staleOutcome = runner.Dispatch(inFlight, 1);
            Assert.Equal("rejected", staleOutcome.Status); Assert.Equal(sent, writes.Count); await Exchange([staleOutcome]);

            // STOP cancels an undelivered confirmation and takes the next delivery slot.
            var pending = Command("confirm") with
            { Id = 1, ExpectedPromptId = Status().GetProperty("operatorPrompt").GetProperty("promptId").GetGuid() };
            await Queue(pending); var stop = Command("stop"); await Queue(stop);
            var stopDelivery = Claimed(await Exchange()); Assert.Equal(stop.RequestId, stopDelivery.RequestId);
            Assert.Equal("rejected", await State(pending.RequestId));
            var stopped = runner.Dispatch(stopDelivery, 1); Assert.Equal("accepted", stopped.Status);
            Assert.Equal("stop", writes.Last()); Assert.True(Status().GetProperty("recoveryRequired").GetBoolean());
            await Exchange([stopped]);
        }
        finally
        {
            journal.Dispose(); schedule.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
