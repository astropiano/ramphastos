using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Xunit;

namespace Ramphastos.Sync.EfCore.Facts;

/// <summary>
/// Interceptor ↔ journal ↔ DTO parity, run against each registered provider
/// (SQLite always; PostgreSQL when a Docker daemon is reachable).
/// </summary>
public abstract class SyncJournalFactsBase
{
    protected abstract SyncHost CreateHost();

    [SkippableFact]
    public async Task Insert_writes_journal_row_in_same_save()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "one", Qty = 3 };
        h.Db.Orders.Add(wo);
        await h.Db.SaveChangesAsync();

        var row = h.Journal.Should().ContainSingle().Subject;
        row.Tenant.Should().Be("t1");
        row.Aggregate.Should().Be($"wo/{wo.Id}");
        row.AggregateSeq.Should().Be(1);
        row.Tombstone.Should().BeFalse();
        var op = SyncHost.Ops(row).Should().ContainSingle().Subject;
        op.Op.Should().Be(PatchOp.Add);
        JsonNode.DeepEquals(op.Value, SyncHost.Projection.Project(wo)).Should().BeTrue();

        // Journal parity: replaying produces the projected DTO.
        JsonNode.DeepEquals(SyncHost.Replay(row.Aggregate, h.Journal),
            SyncHost.Projection.Project(wo)).Should().BeTrue();
    }

    [SkippableFact]
    public async Task Update_writes_member_diff_not_snapshot()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "a", Qty = 1 };
        h.Db.Orders.Add(wo);
        await h.Db.SaveChangesAsync();

        wo.Title = "b";
        await h.Db.SaveChangesAsync();

        h.Journal.Should().HaveCount(2);
        var row = h.Journal[1];
        row.AggregateSeq.Should().Be(2);
        var op = SyncHost.Ops(row).Should().ContainSingle().Subject;
        op.Op.Should().Be(PatchOp.Replace);
        op.Path.Should().Be("/title");
        op.Value!.GetValue<string>().Should().Be("b");

        JsonNode.DeepEquals(SyncHost.Replay(row.Aggregate, h.Journal),
            SyncHost.Projection.Project(wo)).Should().BeTrue();
    }

    [SkippableFact]
    public async Task Update_with_owned_member_writes_no_phantom_diff()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "a" };
        h.Db.Orders.Add(wo);
        await h.Db.SaveChangesAsync();

        // Owned-type members are separate tracked entries — the before doc
        // must come from the journal, not EF OriginalValues, or every update
        // phantom-adds the whole owned subtree.
        wo.Title = "b";
        await h.Db.SaveChangesAsync();

        SyncHost.Ops(h.Journal[1]).Should().ContainSingle()
            .Which.Path.Should().Be("/title",
                "an unchanged owned subtree must not emit any op");

        // And a genuine owned-member change still diffs down to its leaf.
        wo.Status.Code = "closed";
        await h.Db.SaveChangesAsync();

        SyncHost.Ops(h.Journal[2]).Should().ContainSingle().Which
            .Should().Match<PatchOp>(o => o.Op == PatchOp.Replace
                && o.Path == "/status/code" && o.Value!.GetValue<string>() == "closed");
    }

    [SkippableFact]
    public async Task Scope_migration_journals_snapshot_plus_tombstone()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "a", Dept = "x" };
        h.Db.Orders.Add(wo);
        await h.Db.SaveChangesAsync();

        // Move the aggregate between scopes: a mid-history diff under the new
        // scope can't replay for devices that never received the aggregate —
        // the migration must journal a self-contained snapshot instead.
        wo.Dept = "y";
        await h.Db.SaveChangesAsync();

        h.Journal.Should().HaveCount(3);
        var tomb = h.Journal[1];
        tomb.AggregateSeq.Should().Be(2);
        tomb.Tombstone.Should().BeTrue();
        tomb.Scope.Should().Be("dept/x",
            "the tombstone rides the OLD scope so its holders drop the replica");
        SyncHost.Ops(tomb).Should().ContainSingle().Which
            .Should().Match<PatchOp>(o => o.Op == PatchOp.Remove && o.Path == "");

        var add = h.Journal[2];
        add.AggregateSeq.Should().Be(3);
        add.Tombstone.Should().BeFalse();
        add.Scope.Should().Be("dept/y");
        var op = SyncHost.Ops(add).Should().ContainSingle().Subject;
        op.Op.Should().Be(PatchOp.Add);
        op.Path.Should().Be("");
        JsonNode.DeepEquals(op.Value, SyncHost.Projection.Project(wo)).Should().BeTrue(
            "the new-scope row carries the whole doc — replayable from nothing");

        // Replay parity: post-migration history yields the projected doc.
        JsonNode.DeepEquals(SyncHost.Replay($"wo/{wo.Id}", h.Journal),
            SyncHost.Projection.Project(wo)).Should().BeTrue();
    }

    [SkippableFact]
    public async Task Delete_writes_tombstone()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "x" };
        h.Db.Orders.Add(wo);
        await h.Db.SaveChangesAsync();

        h.Db.Orders.Remove(wo);
        await h.Db.SaveChangesAsync();

        h.Journal.Should().HaveCount(2);
        var row = h.Journal[1];
        row.Tombstone.Should().BeTrue();
        SyncHost.Ops(row).Should().ContainSingle().Which.Op.Should().Be(PatchOp.Remove);
    }

    [SkippableFact]
    public async Task Rollback_leaves_no_journal()
    {
        await using var h = CreateHost();
        await using var tx = await h.Db.Database.BeginTransactionAsync();
        h.Db.Orders.Add(new WorkOrder { Title = "ghost" });
        await h.Db.SaveChangesAsync();
        h.Journal.Should().HaveCount(1); // rows written inside the ambient tx

        await tx.RollbackAsync();

        h.Db.ChangeTracker.Clear();
        h.Journal.Should().BeEmpty("journal rows share the transaction");
        (await h.Db.Orders.CountAsync()).Should().Be(0);
    }

    [SkippableFact]
    public async Task Unprojected_changes_write_no_row()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "a" };
        h.Db.Orders.Add(wo);
        await h.Db.SaveChangesAsync();

        wo.InternalNote = "not synced";
        await h.Db.SaveChangesAsync();

        h.Journal.Should().HaveCount(1, "unprojected diffs produce empty diffs");
    }

    [SkippableFact]
    public async Task Group_marks_all_rows_atomic_and_semantic_posts_land()
    {
        await using var h = CreateHost();
        var wo = new WorkOrder { Title = "a" };
        h.Db.Orders.Add(wo);
        h.Capture.BeginGroup("t-1", new JsonObject { ["kind"] = "transfer" });
        h.Capture.Post(new AggregateKey("transfer/9"),
            [new PatchOp { Op = PatchOp.Replace, Path = "/state", Value = JsonValue.Create("ok") }]);
        await h.Db.SaveChangesAsync();

        h.Journal.Should().HaveCount(2);
        h.Journal.Should().OnlyContain(j => j.GroupId == "t-1");
        var posted = h.Journal.Should().ContainSingle(j => j.Aggregate == "transfer/9").Subject;
        posted.AggregateSeq.Should().Be(1);
        SyncHost.Ops(posted).Should().ContainSingle()
            .Which.Path.Should().Be("/state");

        // Capture is drained: the next save carries no group.
        wo.Title = "b";
        await h.Db.SaveChangesAsync();
        h.Journal.Last().GroupId.Should().BeNull();
    }

    [SkippableFact]
    public async Task Aggregates_have_independent_sequences()
    {
        await using var h = CreateHost();
        var a = new WorkOrder { Title = "a" };
        var b = new WorkOrder { Title = "b" };
        h.Db.Orders.AddRange(a, b);
        await h.Db.SaveChangesAsync();

        h.Journal.Should().HaveCount(2)
            .And.OnlyContain(j => j.AggregateSeq == 1);
    }
}

/// <summary>Runs the suite on SQLite — always available.</summary>
public class SqliteSyncJournalFacts : SyncJournalFactsBase, IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    protected override SyncHost CreateHost()
    {
        _connection.Open();
        return SyncHost.Create(o => o.UseSqlite(_connection));
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}

/// <summary>
/// The same suite on Testcontainers PostgreSQL — the canonical target store.
/// Skipped when no Docker daemon is reachable.
/// </summary>
public class PgSyncJournalFacts : SyncJournalFactsBase, IAsyncLifetime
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

    protected override SyncHost CreateHost()
    {
        Skip.IfNot(DockerAvailable, "no Docker daemon for Testcontainers PostgreSQL");
        return SyncHost.Create(o => o.UseNpgsql(_pg!.GetConnectionString()));
    }

    public async Task DisposeAsync()
    {
        if (_pg is not null) await _pg.DisposeAsync();
    }
}
