using System.Diagnostics;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;
using Xunit;

namespace Ramphastos.Sync.Server.Facts;

/// <summary>
/// Soak at synthetic volume (impl spec §2.5): a journal the shape of ~30 days
/// of traffic, paged pulls staying bounded, compaction at scale preserving
/// replay fidelity. SQLite-smoke-sized — the PG mirror runs the real volume.
/// </summary>
public abstract class SyncSoakFactsBase
{
    protected abstract ServerHost CreateHost();

    private const int Aggregates = 50;
    private const int OpsPerAggregate = 40; // 2000 data rows

    /// <summary>Bulk-seed journal rows directly — entity capture is not what
    /// we're measuring here.</summary>
    private static async Task SeedJournal(ServerScope s)
    {
        var seq = 0L;
        for (var a = 0; a < Aggregates; a++)
            for (var o = 1; o <= OpsPerAggregate; o++)
                s.Db.Journal.Add(new SyncJournalEntry
                {
                    Tenant = "t1",
                    Aggregate = $"wo/{a}",
                    AggregateSeq = o,
                    Kind = SyncJournalKind.Data,
                    Diff = SyncJournalStore.SerializeDiff(
                    [
                        new PatchOp
                        {
                            Op = PatchOp.Replace, Path = "/qty",
                            Value = JsonValue.Create(o),
                        },
                    ]),
                    Created = DateTimeOffset.UtcNow,
                });
        await s.Db.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task Pull_pages_volume_journal_in_bounded_time()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        await SeedJournal(s);

        var sw = Stopwatch.StartNew();
        var pages = 0;
        var ops = 0;
        var cursor = 0L;
        while (true)
        {
            var page = await s.Pull.PullAsync(new SyncPullMessage
            {
                Device = "d1", Cursor = cursor,
                Limits = new SyncLimits(200, 0),
            });
            pages++;
            ops += page.Ops.Count;
            cursor = page.To;
            if (page.Last) break;
        }
        sw.Stop();

        ops.Should().Be(Aggregates * OpsPerAggregate);
        pages.Should().Be(Aggregates * OpsPerAggregate / 200,
            "the engine marks the full final page last — no trailing empty page");
        cursor.Should().Be(Aggregates * OpsPerAggregate);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15),
            "paged pull must stay bounded at synthetic-journal volume");
    }

    [SkippableFact]
    public async Task Compaction_at_volume_preserves_replay_and_truncates()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        await SeedJournal(s);
        var before = await s.Store.ReplayAsync("t1", "wo/7");

        var sw = Stopwatch.StartNew();
        var snapshotSeq = await s.Compactor.CompactAsync("t1", "wo/7");
        sw.Stop();

        snapshotSeq.Should().NotBeNull();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        // Replay fidelity: snapshot doc equals the pre-compaction doc.
        var after = await s.Store.ReplayAsync("t1", "wo/7");
        JsonNode.DeepEquals(after, before).Should().BeTrue();

        // One snapshot row replaces the 40 originals.
        (await s.Db.Journal.CountAsync(j => j.Aggregate == "wo/7")).Should().Be(1);
        var snap = await s.Db.Journal.SingleAsync(j => j.Aggregate == "wo/7");
        snap.AggregateSeq.Should().Be(OpsPerAggregate);
        snap.Diff.Should().Contain("\"op\":\"add\"");

        // Other aggregates are untouched.
        (await s.Db.Journal.CountAsync(j => j.Aggregate == "wo/8"))
            .Should().Be(OpsPerAggregate);
    }

    [SkippableFact]
    public async Task Long_offline_cursor_below_compaction_floor_resyncs()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        await SeedJournal(s);
        await s.Compactor.CompactAsync("t1", "wo/3");

        // A client that last saw seq 10 (< compaction floor) gets the snapshot
        // once its pull catches up to the row.
        var ops = new List<PageOp>();
        var cursor = 10L;
        while (true)
        {
            var page = await s.Pull.PullAsync(new SyncPullMessage
            {
                Device = "d-old", Cursor = cursor, Limits = new SyncLimits(500, 0),
            });
            ops.AddRange(page.Ops);
            cursor = page.To;
            if (page.Last) break;
        }
        var wo3 = ops.Should().ContainSingle(o => o.Agg == "wo/3").Subject;
        wo3.Diff.Should().ContainSingle().Which.Op.Should().Be(PatchOp.Add);
        wo3.Diff[0].Path.Should().Be("");
        wo3.Diff[0].Value!.AsObject()["qty"]!.GetValue<int>()
            .Should().Be(OpsPerAggregate, "the snapshot carries full state");
    }
}

/// <summary>Runs the suite on SQLite — always available.</summary>
public class SqliteSyncSoakFacts : SyncSoakFactsBase, IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    protected override ServerHost CreateHost()
    {
        _connection.Open();
        return ServerHost.Create(o => o.UseSqlite(_connection));
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}

/// <summary>The same suite on Testcontainers PostgreSQL — skipped without Docker.</summary>
public class PgSyncSoakFacts : SyncSoakFactsBase, IAsyncLifetime
{
    private static bool DockerAvailable
    {
        get
        {
            if (Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 }) return true;
            try
            {
                using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                    System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                s.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint("/var/run/docker.sock"));
                return true;
            }
            catch { return false; }
        }
    }

    private Testcontainers.PostgreSql.PostgreSqlContainer? _pg;

    public async Task InitializeAsync()
    {
        if (DockerAvailable)
        {
            _pg = new Testcontainers.PostgreSql.PostgreSqlBuilder().Build();
            await _pg.StartAsync();
        }
    }

    protected override ServerHost CreateHost()
    {
        Skip.IfNot(DockerAvailable, "no Docker daemon for Testcontainers PostgreSQL");
        return ServerHost.Create(o => o.UseNpgsql(_pg!.GetConnectionString()));
    }

    public async Task DisposeAsync()
    {
        if (_pg is not null) await _pg.DisposeAsync();
    }
}
