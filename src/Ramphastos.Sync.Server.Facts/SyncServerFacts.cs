using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;
using Xunit;

namespace Ramphastos.Sync.Server.Facts;

/// <summary>
/// Server-side integration: journal ↔ pull ↔ push ↔ cursor ↔ compaction,
/// run against each registered provider (SQLite always; PostgreSQL when a
/// Docker daemon is reachable).
/// </summary>
public abstract class SyncServerFactsBase
{
    protected abstract ServerHost CreateHost();

    private static PushOp Push(string id, string agg, long @base, params PatchOp[] diff) =>
        new() { Id = id, Agg = agg, Base = @base, Diff = [.. diff] };

    private static PatchOp Replace(string path, object? value) =>
        new() { Op = PatchOp.Replace, Path = path, Value = JsonValue.Create(value) };

    private static PatchOp AddRoot(JsonObject doc) =>
        new() { Op = PatchOp.Add, Path = "", Value = doc };

    private async Task<WorkOrder> Seed(ServerScope s, string title = "wo", string? dept = null)
    {
        var wo = new WorkOrder { Title = title, Dept = dept };
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();
        return wo;
    }

    [SkippableFact]
    public async Task Pull_delivers_new_ops_and_advances_cursor()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);

        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1", Cursor = 0 });
        page.Last.Should().BeTrue();
        page.From.Should().Be(0);
        page.To.Should().Be(1);
        var op = page.Ops.Should().ContainSingle().Subject;
        op.Agg.Should().Be($"wo/{wo.Id}");
        op.Seq.Should().Be(1);
        op.Diff.Should().ContainSingle().Which.Op.Should().Be(PatchOp.Add);

        (await s.Db.Cursors.SingleAsync()).LastSeq.Should().Be(1);

        var again = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1", Cursor = page.To });
        again.Ops.Should().BeEmpty();
        again.Last.Should().BeTrue();
    }

    [SkippableFact]
    public async Task Pull_filters_out_of_scope_rows_at_delivery_time()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1, new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        var a = await Seed(s, dept: "a");
        var b = await Seed(s, dept: "b");

        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1", Cursor = 0 });
        page.Ops.Should().ContainSingle(o => o.Agg == $"wo/{b.Id}",
            "dept/a is out of profile — delivery-time filtering");
        page.To.Should().Be(2, "the cursor still advances past filtered rows");
    }

    [SkippableFact]
    public async Task Pull_capability_first_and_revoke_shrinks_next_page()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a", "dept/b" }, FieldWhitelist.All);
        var a = await Seed(s, dept: "a");
        var b = await Seed(s, dept: "b");

        var first = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1", Profile = 1, Cursor = 0 });
        first.Ops.Should().HaveCount(2);

        // Mid-disconnect revoke: capability row + profile bump to v2 {dept/b}.
        s.Capture.PostCapability(new CapabilityOp { Op = "revoke", Scope = "dept/a" });
        s.Profiles.Profile = new SyncProfile(2, new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        await s.Db.SaveChangesAsync();
        var wo2 = new WorkOrder { Title = "later", Dept = "a" };
        s.Db.Orders.Add(wo2);
        await s.Db.SaveChangesAsync();

        var next = await s.Pull.PullAsync(
            new SyncPullMessage { Device = "d1", Profile = 1, Cursor = first.To });
        next.Profile.Should().Be(2);
        next.Capability.Select(c => c.Op).Should().Equal("profile-bump", "revoke");
        next.Ops.Should().BeEmpty("the dept/a row after revoke never reaches the client");
    }

    [SkippableFact]
    public async Task Cursor_is_independent_per_device()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);

        await s.Pull.PullAsync(new SyncPullMessage { Device = "d1", Cursor = 0 });
        var d2 = await s.Pull.PullAsync(new SyncPullMessage { Device = "d2", Cursor = 0 });
        d2.Ops.Should().ContainSingle(o => o.Agg == $"wo/{wo.Id}",
            "a second device replays the journal from its own cursor");
        s.Db.Cursors.Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task Tenant_isolation_alpha_never_sees_beta()
    {
        await using var h = CreateHost();
        await using var alpha = h.Scope("alpha");
        await using var beta = h.Scope("beta");
        await Seed(alpha);

        var betaPage = await beta.Pull.PullAsync(new SyncPullMessage { Device = "d1", Cursor = 0 });
        betaPage.Ops.Should().BeEmpty();
        alpha.Db.Journal.Should().OnlyContain(j => j.Tenant == "alpha");
    }

    [SkippableFact]
    public async Task Push_clean_base_acks_journals_and_applies_domain()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var id = Guid.NewGuid();
        var doc = new JsonObject
        {
            ["id"] = id.ToString(), ["title"] = "pushed", ["qty"] = 7,
            ["note"] = "n", ["dept"] = null,
        };

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", $"wo/{id}", 0, AddRoot(doc))],
        });

        result.Acks.Should().Equal("c-1");
        result.Conflicts.Should().BeEmpty();
        var row = s.Db.Journal.Should().ContainSingle().Subject;
        row.OpId.Should().Be("c-1");
        row.AggregateSeq.Should().Be(1);
        (await s.Db.Orders.SingleAsync()).Title.Should().Be("pushed");
    }

    [SkippableFact]
    public async Task Push_is_idempotent_by_op_id()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var id = Guid.NewGuid();
        var doc = new JsonObject { ["title"] = "x" };
        var push = new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", $"wo/{id}", 0, AddRoot(doc))],
        };

        await s.Intake.PushAsync(push);
        var again = await s.Intake.PushAsync(push);

        again.Acks.Should().Equal("c-1");
        s.Db.Journal.Should().ContainSingle("a retried op produces exactly one ledger row");
    }

    [SkippableFact]
    public async Task Push_group_is_all_or_nothing()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);                       // aggSeq 1
        wo.Title = "server";
        await s.Db.SaveChangesAsync();                // aggSeq 2 — diverges

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops =
            [
                Push("c-1", $"wo/{Guid.NewGuid()}", 0, AddRoot(new JsonObject { ["title"] = "clean" }))
                    with { Group = "g-1" },
                Push("c-2", $"wo/{wo.Id}", 1, Replace("/title", "client"))
                    with { Group = "g-1" },
            ],
        });

        result.Acks.Should().BeEmpty();
        result.Conflicts.Should().HaveCount(2, "one member's divergence conflicts the whole group");
        s.Db.Journal.Should().HaveCount(2, "no op rows journaled for the aborted group");
        s.Db.Conflicts.Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task Push_disjoint_divergence_auto_merges()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);                       // aggSeq 1, client base
        wo.Title = "server-title";
        await s.Db.SaveChangesAsync();                // aggSeq 2: /title diverged

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", $"wo/{wo.Id}", 1, Replace("/note", "client-note"))],
        });

        result.Acks.Should().Equal("c-1");
        var row = s.Db.Journal.OrderBy(j => j.Seq).Last();
        row.AggregateSeq.Should().Be(3);
        row.OpId.Should().Be("c-1");
        SyncJournalStore.DeserializeDiff(row).Should().ContainSingle()
            .Which.Path.Should().Be("/note");
        var replay = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}");
        replay["title"]!.GetValue<string>().Should().Be("server-title");
        replay["note"]!.GetValue<string>().Should().Be("client-note");
    }

    [SkippableFact]
    public async Task Push_overlapping_divergence_conflicts_with_both_diffs()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);
        wo.Title = "server-title";
        await s.Db.SaveChangesAsync();

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-9", $"wo/{wo.Id}", 1, Replace("/title", "client-title"))],
        });

        var c = result.Conflicts.Should().ContainSingle().Subject;
        c.Op.Should().Be("c-9");
        c.Base.Should().Be(1);
        c.Current.Should().Be(2);
        c.TheirDiff.Should().ContainSingle().Which.Value!.GetValue<string>()
            .Should().Be("server-title");
        c.OurDiff.Should().ContainSingle().Which.Value!.GetValue<string>()
            .Should().Be("client-title");

        var stored = s.Db.Conflicts.Should().ContainSingle().Subject;
        stored.State.Should().Be(SyncConflictStates.Open);
        s.Db.Journal.Should().HaveCount(2, "the conflicted op never journals");

        // Re-push returns the stored record, never a second conflict.
        var again = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-9", $"wo/{wo.Id}", 1, Replace("/title", "client-title"))],
        });
        again.Conflicts.Should().ContainSingle();
        s.Db.Conflicts.Should().HaveCount(1);
    }

    [SkippableFact]
    public async Task Push_rejection_becomes_conflict_with_reason()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Handler.On = _ => new IntakeVerdict.Reject("qty below zero not allowed");

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-3", $"wo/{Guid.NewGuid()}", 0,
                AddRoot(new JsonObject { ["qty"] = -1 }))],
        });

        result.Acks.Should().BeEmpty();
        s.Db.Conflicts.Should().ContainSingle()
            .Which.Reason.Should().Be("qty below zero not allowed");
        s.Db.Journal.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Tombstone_propagates_and_delete_of_unseen_is_noop()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);

        var del = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("d-1", $"wo/{wo.Id}", 1,
                new PatchOp { Op = PatchOp.Remove, Path = "" })],
        });
        del.Acks.Should().Equal("d-1");
        var tomb = s.Db.Journal.OrderBy(j => j.Seq).Last();
        tomb.Tombstone.Should().BeTrue();
        tomb.OpId.Should().Be("d-1");
        SyncJournalStore.DeserializeDiff(tomb).Should().ContainSingle()
            .Which.Op.Should().Be(PatchOp.Remove);

        var noop = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("d-2", $"wo/{Guid.NewGuid()}", 0,
                new PatchOp { Op = PatchOp.Remove, Path = "" })],
        });
        noop.Acks.Should().Equal("d-2");
        s.Db.Journal.Where(j => j.OpId == "d-2").Should().BeEmpty(
            "deleting an aggregate the journal never saw leaves no row");
    }

    [SkippableFact]
    public async Task Compaction_snapshot_preserves_pulls_for_cursors_below_floor()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s);
        wo.Title = "v2";
        await s.Db.SaveChangesAsync();
        wo.Title = "v3";
        await s.Db.SaveChangesAsync();

        (await s.Compactor.CompactAsync("t1", $"wo/{wo.Id}")).Should().NotBeNull();
        s.Db.Journal.Should().ContainSingle("history collapsed to one snapshot row");

        // A device that never pulled gets the full snapshot — no silent gap.
        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "late", Cursor = 0 });
        var op = page.Ops.Should().ContainSingle().Subject;
        op.Diff.Should().ContainSingle().Which.Op.Should().Be(PatchOp.Add);
        var replay = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}");
        replay["title"]!.GetValue<string>().Should().Be("v3");
        (await s.Db.Orders.SingleAsync()).Title.Should().Be("v3");
    }

    [SkippableFact]
    public async Task Blob_chunks_append_at_offset_and_resume()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var hello = "hello-ramphastos"u8.ToArray();

        (await s.Store.AppendBlobAsync("t1", "b-1", 0, hello[..5], default)).Should().Be(5);
        // Resume handshake: client reads length, appends at it.
        var blob = await s.Store.GetBlobAsync("t1", "b-1", default);
        (await s.Store.AppendBlobAsync("t1", "b-1", blob!.Data.LongLength, hello[5..], default))
            .Should().Be(16);
        await s.Db.SaveChangesAsync();

        var act = async () => await s.Store.AppendBlobAsync("t1", "b-1", 0, hello[..1], default);
        await act.Should().ThrowAsync<InvalidOperationException>(
            "non-contiguous offsets are rejected");

        var stored = await s.Store.GetBlobAsync("t1", "b-1", default);
        stored!.Data.Should().Equal(hello);
    }

    [SkippableFact]
    public async Task Superseded_capability_ops_never_deliver()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        // Revoke then re-grant for the same scope while the device is offline —
        // delivering the stale revoke would purge a resync's rebuilt replicas.
        s.Capture.PostCapability(new CapabilityOp
        {
            Op = CapabilityOpKind.Revoke, Scope = "dept/a",
        });
        s.Capture.PostCapability(new CapabilityOp
        {
            Op = CapabilityOpKind.Grant, Scope = "dept/a",
        });
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1", Cursor = 0 });
        page.Capability.Where(c => c.Op != CapabilityOpKind.ProfileBump)
            .Should().ContainSingle(c => c.Op == CapabilityOpKind.Grant,
                "only the terminal op per scope delivers");
    }

    [SkippableFact]
    public async Task Grant_delivery_carries_scope_resync_point()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        await Seed(s, dept: "a"); // data row at seq 1
        s.Capture.PostCapability(new CapabilityOp
        {
            Op = CapabilityOpKind.Grant, Scope = "dept/a",
        });
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(
            new SyncPullMessage { Device = "d1", Profile = 1, Cursor = 1 });
        var grant = page.Capability.Should()
            .ContainSingle(c => c.Op == CapabilityOpKind.Grant).Subject;
        grant.Meta!["from_seq"]!.GetValue<long>().Should().Be(0,
            "one before the scope's first data row — the rewind floor");
    }

    [SkippableFact]
    public async Task Push_into_out_of_scope_aggregate_conflicts()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        var wo = await Seed(s, dept: "a");

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", $"wo/{wo.Id}", 1, Replace("/title", "sneaky"))],
        });

        result.Acks.Should().BeEmpty();
        result.Conflicts.Should().ContainSingle();
        s.Db.Conflicts.Should().ContainSingle().Which.Reason
            .Should().Contain("dept/a");
        s.Db.Journal.Should().HaveCount(1, "only the seed row journaled");
    }

    [SkippableFact]
    public async Task Accepted_push_row_keeps_the_aggregates_scope()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await Seed(s, dept: "a");

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", $"wo/{wo.Id}", 1, Replace("/title", "client"))],
        });

        result.Acks.Should().Equal("c-1");
        s.Db.Journal.OrderBy(j => j.Seq).Last().Scope.Should().Be("dept/a",
            "a null scope would broadcast the row to every profile");
    }

    [SkippableFact]
    public async Task Create_tagged_through_the_verdict_scope_journals_it()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        // The host derives the new aggregate's scope and returns it on Accept.
        s.Handler.On = _ => new IntakeVerdict.Accept(Scope: "dept/a");
        var agg = $"wo/{Guid.NewGuid()}";

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", agg, 0, AddRoot(new JsonObject { ["title"] = "new" }))],
        });

        result.Acks.Should().Equal("c-1");
        s.Db.Journal.Should().ContainSingle().Which.Scope.Should().Be("dept/a",
            "a create has no journal scope to inherit — null would broadcast");
    }

    [SkippableFact]
    public async Task Create_into_a_scope_the_profile_may_not_write_conflicts()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        s.Handler.On = _ => new IntakeVerdict.Accept(Scope: "dept/b");
        var agg = $"wo/{Guid.NewGuid()}";

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops = [Push("c-1", agg, 0, AddRoot(new JsonObject { ["title"] = "new" }))],
        });

        result.Acks.Should().BeEmpty();
        result.Conflicts.Should().ContainSingle();
        s.Db.Journal.Should().BeEmpty("the rejected create journals nothing");
    }

    [SkippableFact]
    public async Task Journal_rejects_duplicate_aggregate_seq()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var agg = $"wo/{Guid.NewGuid()}";
        for (var i = 0; i < 2; i++)
            s.Db.Journal.Add(new SyncJournalEntry
            {
                Tenant = "t1", Aggregate = agg, AggregateSeq = 1,
                Diff = "[]", Created = DateTimeOffset.UtcNow,
            });

        var act = () => s.Db.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>(
            "the unique (tenant, aggregate, aggregate_seq) index guards replay order");
    }

    [SkippableFact]
    public async Task Replay_resumes_after_tombstone_when_id_is_reused()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = await Seed(s, "first-incarnation");

        s.Db.Orders.Remove(wo);
        await s.Db.SaveChangesAsync();               // tombstone at aggSeq 2
        s.Db.Orders.Add(new WorkOrder { Id = wo.Id, Title = "second-incarnation" });
        await s.Db.SaveChangesAsync();               // aggSeq 3 under the same id

        var doc = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}");
        doc["title"]!.GetValue<string>().Should().Be("second-incarnation",
            "rows after the tombstone belong to the new incarnation");
        var @base = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}", upTo: 1);
        @base["title"]!.GetValue<string>().Should().Be("first-incarnation",
            "bounded replay still reconstructs the earlier incarnation");
    }

    [SkippableFact]
    public async Task Duplicate_op_ids_within_one_push_are_deduped()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var doc = new JsonObject { ["title"] = "x" };

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d1",
            Ops =
            [
                Push("c-1", $"wo/{Guid.NewGuid()}", 0, AddRoot(doc)),
                Push("c-1", $"wo/{Guid.NewGuid()}", 0, AddRoot(doc)),
            ],
        });

        result.Acks.Should().Equal("c-1");
        s.Db.Journal.Should().ContainSingle(
            "the second occurrence never reaches the ledger");
    }
}

/// <summary>Runs the suite on SQLite — always available.</summary>
public class SqliteSyncServerFacts : SyncServerFactsBase, IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    protected override ServerHost CreateHost()
    {
        _connection.Open();
        return ServerHost.Create(o => o.UseSqlite(_connection));
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}

/// <summary>
/// The same suite on Testcontainers PostgreSQL — the canonical target store.
/// Skipped when no Docker daemon is reachable.
/// </summary>
public class PgSyncServerFacts : SyncServerFactsBase, IAsyncLifetime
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
