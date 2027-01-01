using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;
using Ramphastos.Sync.Server;
using Xunit;

namespace Ramphastos.Sync.Client.Facts;

/// <summary>
/// Client engine facts — outbox/pending/page-apply/conflicts — wired against a
/// real Sync.Server through the loopback transport (full client↔server
/// round-trip). Client store runs on SQLite in-memory.
/// </summary>
public class SqliteSyncClientFacts : IAsyncLifetime
{
    private SqliteConnection? _serverConn;
    private SqliteConnection? _clientConn;

    public Task InitializeAsync()
    {
        _serverConn = new SqliteConnection("Data Source=:memory:");
        _clientConn = new SqliteConnection("Data Source=:memory:");
        _serverConn.Open();
        _clientConn.Open();
        return Task.CompletedTask;
    }

    private ClientHarness CreateHost() => ClientHarness.Create(
        o => o.UseSqlite(_serverConn!),
        o => o.UseSqlite(_clientConn!));

    public async Task DisposeAsync()
    {
        if (_clientConn is not null) await _clientConn.DisposeAsync();
        if (_serverConn is not null) await _serverConn.DisposeAsync();
    }

    [Fact]
    public async Task Mutate_enqueues_diff_and_marks_view_pending()
    {
        await using var h = CreateHost();
        var agg = new AggregateKey($"wo/{Guid.NewGuid()}");

        var op = await h.Client.MutateAsync(agg,
            d => { d["title"] = "draft"; d["qty"] = 2; return d; });

        op.Should().NotBeNull();
        op!.OpId.Should().StartWith("c-");
        op.BaseSeq.Should().Be(0);
        h.ClientDb.Outbox.Should().ContainSingle();

        var view = await h.Client.GetAsync(agg);
        view.Pending.Should().BeTrue();
        view.PendingPaths.Should().Contain(KeyedPath.Parse("/title"));
        view.Doc["title"]!.GetValue<string>().Should().Be("draft");
    }

    [Fact]
    public async Task Mutate_composes_on_top_of_pending()
    {
        await using var h = CreateHost();
        var agg = new AggregateKey($"wo/{Guid.NewGuid()}");
        await h.Client.MutateAsync(agg, d => { d["qty"] = 1; return d; });
        await h.Client.MutateAsync(agg, d => { d["qty"] = 5; return d; });

        h.ClientDb.Outbox.Should().HaveCount(2);
        var view = await h.Client.GetAsync(agg);
        view.Doc["qty"]!.GetValue<int>().Should().Be(5,
            "the second mutate sees the first pending diff");
    }

    [Fact]
    public async Task Pull_applies_page_and_advances_cursor()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("seeded");

        var page = await h.Client.PullAsync();

        page.Last.Should().BeTrue();
        var view = await h.Client.GetAsync(new AggregateKey($"wo/{wo.Id}"));
        view.Doc["title"]!.GetValue<string>().Should().Be("seeded");
        view.BaseSeq.Should().Be(1);
        (await h.Store.GetCursorAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Profile_bump_updates_scopes()
    {
        await using var h = CreateHost();
        await h.SeedServer(dept: "a");
        await h.Client.PullAsync();

        // Server-side profile change → page emits profile-bump before data ops.
        h.S.Profiles.Profile = new SyncProfile(2,
            new HashSet<string> { "dept/a", "dept/x" }, FieldWhitelist.All);
        await h.Client.PullAsync();

        var (version, scopes) = await h.Store.GetProfileAsync();
        version.Should().Be(2);
        scopes.Should().BeEquivalentTo("dept/a", "dept/x");
    }

    [Fact]
    public async Task Profile_bump_resyncs_only_uncovered_scopes()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a", "dept/b" }, FieldWhitelist.All);
        await h.SeedServer("held-a", dept: "a");
        await h.SeedServer("held-b", dept: "b");
        // dept/x history written while the profile can't see it — the cursor
        // passes it filtered, so the later grant owes a resync.
        var woX = await h.SeedServer("newscope", dept: "x");
        await h.Client.PullAllAsync();

        // Bump adds dept/x — the server's resync map carries floors for every
        // scope with rows, but only the gained scope is owed a replay.
        h.S.Profiles.Profile = new SyncProfile(2,
            new HashSet<string> { "dept/a", "dept/b", "dept/x" },
            FieldWhitelist.All);
        var bump = await h.Client.PullAsync();
        bump.Capability.Should().Contain(c => c.Op == CapabilityOpKind.ProfileBump);

        // Drain the resync: the rewind starts at dept/x's floor, so not one
        // held-scope row is re-delivered — firing on "floor < cursor" alone
        // would replay dept/a and dept/b wholesale.
        var delivered = new List<PageOp>();
        SyncPageMessage page;
        do { page = await h.Client.PullAsync(); delivered.AddRange(page.Ops); }
        while (!page.Last);
        delivered.Where(o => o.Scope is "dept/a" or "dept/b").Should().BeEmpty(
            "held-and-covered scopes must not rewind on a profile bump");
        delivered.Should().Contain(o => o.Agg == $"wo/{woX.Id}",
            "the gained scope replays its history");
        (await h.Store.GetUncoveredScopesAsync()).Should().BeEmpty(
            "the resync's rewind commit clears the coverage flag");
        (await h.Client.GetAsync(new AggregateKey($"wo/{woX.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("newscope");
    }

    [Fact]
    public async Task Apply_failure_requests_resync_and_repairs_replica()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("base", dept: "a");
        var wo2 = await h.SeedServer("sibling", dept: "a");
        await h.Client.PullAllAsync();
        var agg = new AggregateKey($"wo/{wo.Id}");
        var sibling = new AggregateKey($"wo/{wo2.Id}");

        // Corrupt the replica base — an array doc makes every member op's
        // Set(int.Parse(key)) throw: the legacy client's poison-delta analog.
        var r = (await h.Store.GetReplicaAsync(agg.ToString()))!;
        await h.Store.PutReplicaAsync(new ClientReplica
        {
            Aggregate = r.Aggregate,
            Scope = r.Scope,
            BaseSeq = r.BaseSeq,
            Doc = "[]",
        });

        // A server update delivers a `replace /title` op that cannot apply.
        wo.Title = "repaired";
        wo2.Title = "sibling-updated";
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAllAsync();

        // The repair replay rebuilt the aggregate whole — both the failed
        // op's effect and the sibling's clean update are present.
        var rep = JsonNode.Parse(
            (await h.Store.GetReplicaAsync(agg.ToString()))!.Doc)!;
        rep["title"]!.GetValue<string>().Should().Be("repaired");
        JsonNode.Parse((await h.Store.GetReplicaAsync(sibling.ToString()))!.Doc)!
            ["title"]!.GetValue<string>().Should().Be("sibling-updated");
        (await h.Store.GetUncoveredScopesAsync()).Should().BeEmpty(
            "the repair resync clears the scope's flag");
        var conflicts = await h.Store.GetConflictsAsync();
        conflicts.Should().Contain(c =>
            c.State == ClientConflictStates.RepairFailed && c.Aggregate == agg.ToString());
        rep.ToJsonString().Should().Be(
            (await h.ServerReplay(agg.ToString())).ToJsonString(),
            "replica converges byte-identical to the journal replay");
    }

    [Fact]
    public async Task ResyncScope_replays_scope_from_its_floor()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("base", dept: "a");
        await h.Client.PullAllAsync();
        var agg = new AggregateKey($"wo/{wo.Id}");

        // Corrupt the replica, then ask for the scope's replay directly —
        // the legacy client's resync-request analog.
        var r = (await h.Store.GetReplicaAsync(agg.ToString()))!;
        await h.Store.PutReplicaAsync(new ClientReplica
        {
            Aggregate = r.Aggregate, Scope = r.Scope,
            BaseSeq = r.BaseSeq, Doc = "[]",
        });
        await h.Client.ResyncScopeAsync("dept/a");

        var rep = JsonNode.Parse(
            (await h.Store.GetReplicaAsync(agg.ToString()))!.Doc)!;
        rep["title"]!.GetValue<string>().Should().Be("base",
            "the replayed root add rebuilds the replica whole");
    }

    [Fact]
    public async Task Resolution_op_marks_queued_conflict_resolved()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer();
        var agg = new AggregateKey($"wo/{wo.Id}");
        await h.Client.PullAsync();

        // Server moves on; the client's push diverges → conflicted queue entry.
        var entity = await h.S.Db.Orders.FindAsync(wo.Id);
        entity!.Title = "server-moved";
        await h.S.Db.SaveChangesAsync();
        await h.Client.MutateAsync(agg, d => { d["title"] = "client-edit"; return d; });
        await h.Client.PushAsync();

        var queued = await h.ClientDb.Conflicts.SingleAsync();
        queued.State.Should().Be(ClientConflictStates.Conflicted);
        queued.ServerId.Should().NotBeNull();

        // Resolver declines → resolution row → pull transitions the queue entry.
        var conflict = await h.S.Db.Conflicts.SingleAsync();
        await h.S.Conflicts.ResolveAsync(conflict.Id, SyncResolutionMode.Theirs,
            null, "server wins");
        await h.Client.PullAsync();

        var entry = await h.ClientDb.Conflicts.SingleAsync();
        entry.State.Should().Be(ClientConflictStates.Resolved);
        entry.Outcome.Should().Be("theirs");
        entry.Reason.Should().Be("server wins");
        entry.ServerId.Should().Be(conflict.Id.ToString("N"));
    }

    [Fact]
    public async Task Revoke_purges_scope_and_moves_pending_to_conflicts()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("scoped", dept: "a");
        await h.Client.PullAsync();
        var agg = new AggregateKey($"wo/{wo.Id}");
        (await h.Client.GetAsync(agg)).Scope.Should().Be("dept/a");

        await h.Client.MutateAsync(agg, d => { d["title"] = "local-wip"; return d; });

        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Revoke, Scope = "dept/a",
        });
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAsync();

        (await h.Store.GetReplicaAsync(agg.Value)).Should().BeNull(
            "revoked scopes are purged");
        h.ClientDb.Outbox.Should().BeEmpty();
        var conflict = h.ClientDb.Conflicts.Should().ContainSingle().Subject;
        conflict.State.Should().Be(ClientConflictStates.Revoked);
        conflict.OpId.Should().StartWith("c-");
    }

    [Fact]
    public async Task Regrant_after_revoke_resyncs_purged_scope()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("first", dept: "a");
        await h.Client.PullAsync();

        // Revoke mid-disconnect + profile shrinks → the scope purges.
        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Revoke, Scope = "dept/a",
        });
        h.S.Profiles.Profile = new SyncProfile(2,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAsync();
        (await h.Store.GetReplicaAsync($"wo/{wo.Id}")).Should().BeNull("revoke purges");

        // While filtered: a dept/a write the cursor passes unseen, and a
        // dept/b row that does deliver.
        var wo2 = await h.SeedServer("window", dept: "a");
        var woB = await h.SeedServer("other", dept: "b");
        await h.Client.PullAsync();

        // Re-grant + profile re-opens the scope.
        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Grant, Scope = "dept/a",
        });
        h.S.Profiles.Profile = new SyncProfile(3,
            new HashSet<string> { "dept/a", "dept/b" }, FieldWhitelist.All);
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAllAsync();

        (await h.Client.GetAsync(new AggregateKey($"wo/{wo.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("first",
                "purged replicas rebuild from the scope's full history");
        (await h.Client.GetAsync(new AggregateKey($"wo/{wo2.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("window",
                "rows written while filtered re-deliver on resync");
        (await h.Client.GetAsync(new AggregateKey($"wo/{woB.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("other");
    }

    [Fact]
    public async Task Profile_bump_dropping_a_scope_purges_it()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(2,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("scoped", dept: "a");
        await h.Client.PullAsync();
        var agg = new AggregateKey($"wo/{wo.Id}");
        (await h.Client.GetAsync(agg)).Doc["title"]!.GetValue<string>()
            .Should().Be("scoped");

        h.S.Profiles.Profile = new SyncProfile(3,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        await h.Client.PullAsync();

        (await h.Store.GetReplicaAsync(agg.Value)).Should().BeNull(
            "a scope dropped by profile-bump purges like a revoke");
    }

    [Fact]
    public async Task Resync_floor_commits_before_page_position()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        await h.SeedServer("first", dept: "a");
        await h.Client.PullAsync();

        // Revoke mid-disconnect → purge; a filtered write the cursor passes.
        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Revoke, Scope = "dept/a",
        });
        h.S.Profiles.Profile = new SyncProfile(2,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAsync();
        var wo2 = await h.SeedServer("window", dept: "a");
        await h.Client.PullAsync();

        // Re-grant — the resync page. Kill on the second cursor write: the
        // window between advancing past the page and landing the rewind.
        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Grant, Scope = "dept/a",
        });
        h.S.Profiles.Profile = new SyncProfile(3,
            new HashSet<string> { "dept/a", "dept/b" }, FieldWhitelist.All);
        await h.S.Db.SaveChangesAsync();
        var pageTop = h.S.Db.Journal.Max(j => j.Seq);

        var fault = new FaultingStore(h.Store) { KillOnCursorWrite = 2 };
        var killed = new SyncClient(fault, new LoopbackTransport(h.S)) { Device = "dev-1" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => killed.PullAsync());

        (await h.Store.GetCursorAsync()).Should().BeLessThan(pageTop,
            "the resync floor commits first — a mid-commit kill must not "
            + "strand the skipped rows above the cursor");

        fault.KillOnCursorWrite = -1;
        await killed.PullAllAsync();
        (await killed.GetAsync(new AggregateKey($"wo/{wo2.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("window",
                "the rewound pull replays the scope from its first row");
    }

    [Fact]
    public async Task Kill_before_resync_retriggers_on_redelivery()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("first", dept: "a");
        await h.Client.PullAsync();

        // Revoke mid-disconnect → purge; filtered writes the cursor passes.
        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Revoke, Scope = "dept/a",
        });
        h.S.Profiles.Profile = new SyncProfile(2,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAsync();
        var wo2 = await h.SeedServer("window", dept: "a");
        await h.Client.PullAsync();

        // A dept/a row that lands INSIDE the resync page (above cursor) —
        // under a transition-only trigger its mid-history diff would apply
        // onto the purged base on redelivery.
        var wo3 = await h.SeedServer("late", dept: "a");
        h.S.Capture.PostCapability(new Ramphastos.Sync.Protocol.CapabilityOp
        {
            Op = CapabilityOpKind.Grant, Scope = "dept/a",
        });
        h.S.Profiles.Profile = new SyncProfile(3,
            new HashSet<string> { "dept/a", "dept/b" }, FieldWhitelist.All);
        await h.S.Db.SaveChangesAsync();
        var cursorBefore = await h.Store.GetCursorAsync();

        // Kill the rewind write itself: scope stays durably held, the resync
        // intent was in-memory — the redelivered grant must re-fire it.
        var fault = new FaultingStore(h.Store) { KillOnCursorWrite = 1 };
        var killed = new SyncClient(fault, new LoopbackTransport(h.S)) { Device = "dev-1" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => killed.PullAsync());
        (await h.Store.GetCursorAsync()).Should().Be(cursorBefore);

        fault.KillOnCursorWrite = -1;
        await killed.PullAllAsync();

        (await killed.GetAsync(new AggregateKey($"wo/{wo.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("first",
                "redelivery re-fires the resync and replays from the root");
        (await killed.GetAsync(new AggregateKey($"wo/{wo2.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("window");
        (await killed.GetAsync(new AggregateKey($"wo/{wo3.Id}")))
            .Doc["title"]!.GetValue<string>().Should().Be("late",
                "the mid-history row in the resync page replays cleanly");
    }

    [Fact]
    public async Task Inbound_collision_lands_in_conflict_queue()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("v1");
        var agg = new AggregateKey($"wo/{wo.Id}");
        await h.Client.PullAsync();
        await h.Client.MutateAsync(agg, d => { d["title"] = "local"; return d; });

        // Server-side edit to the same field while the client was offline.
        wo.Title = "server";
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAsync();

        var conflict = h.ClientDb.Conflicts.Should().ContainSingle().Subject;
        conflict.State.Should().Be(ClientConflictStates.InboundCollision);
        h.ClientDb.Outbox.Should().BeEmpty("the doomed pending op left the outbox");
        var view = await h.Client.GetAsync(agg);
        view.Doc["title"]!.GetValue<string>().Should().Be("server");
        view.BaseSeq.Should().Be(2);
    }

    [Fact]
    public async Task Push_drains_outbox_exactly_once_per_op_id()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("base");
        var agg = new AggregateKey($"wo/{wo.Id}");
        await h.Client.PullAsync();
        var op = await h.Client.MutateAsync(agg, d => { d["qty"] = 9; return d; });

        var result = await h.Client.PushAsync();

        result.Acks.Should().Equal(op!.OpId);
        h.ClientDb.Outbox.Should().BeEmpty();
        var row = h.S.Db.Journal.OrderBy(j => j.Seq).Last();
        row.OpId.Should().Be(op.OpId);

        // Retry semantics: pushing again sends nothing new.
        var second = await h.Client.PushAsync();
        second.Acks.Should().BeEmpty();
        h.S.Db.Journal.Should().HaveCount(2);
    }

    [Fact]
    public async Task Push_conflict_moves_to_queue_with_both_diffs()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("v1");
        var agg = new AggregateKey($"wo/{wo.Id}");
        await h.Client.PullAsync();
        await h.Client.MutateAsync(agg, d => { d["title"] = "local"; return d; });

        wo.Title = "server";
        await h.S.Db.SaveChangesAsync();
        var result = await h.Client.PushAsync();

        result.Conflicts.Should().ContainSingle();
        h.ClientDb.Outbox.Should().BeEmpty();
        var conflict = h.ClientDb.Conflicts.Should().ContainSingle().Subject;
        conflict.State.Should().Be(ClientConflictStates.Conflicted);
        conflict.ClientDiff.Should().Contain("local");
        conflict.ServerDiff.Should().Contain("server");
    }

    [Fact]
    public async Task Push_reject_queues_conflict_with_the_wire_cause()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("v1");
        var agg = new AggregateKey($"wo/{wo.Id}");
        await h.Client.PullAsync();
        await h.Client.MutateAsync(agg, d => { d["title"] = "local"; return d; });

        h.S.Handler.On = _ => new IntakeVerdict.Reject(
            "profile has no write right for scope 'obj/4412'");
        var result = await h.Client.PushAsync();

        result.Conflicts.Should().ContainSingle();
        var conflict = h.ClientDb.Conflicts.Should().ContainSingle().Subject;
        conflict.State.Should().Be(ClientConflictStates.Conflicted);
        conflict.Reason.Should().Be("profile has no write right for scope 'obj/4412'",
            "the device sees WHY its op conflicted — rights vs. real divergence");
    }

    [Fact]
    public async Task Full_roundtrip_client_change_reaches_server()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("origin");
        var agg = new AggregateKey($"wo/{wo.Id}");

        await h.Client.SyncAsync();
        await h.Client.MutateAsync(agg, d => { d["qty"] = 42; return d; });
        await h.Client.SyncAsync();

        var serverDoc = await h.ServerReplay(agg.Value);
        serverDoc["qty"]!.GetValue<int>().Should().Be(42);
        var view = await h.Client.GetAsync(agg);
        view.Doc["qty"]!.GetValue<int>().Should().Be(42);
        view.BaseSeq.Should().Be(2, "the pushed op echoed back through the journal");
        h.ClientDb.Outbox.Should().BeEmpty();
    }

    [Fact]
    public async Task Outbox_drains_in_fifo_order()
    {
        await using var h = CreateHost();
        var a = new AggregateKey($"wo/{Guid.NewGuid()}");
        var b = new AggregateKey($"wo/{Guid.NewGuid()}");
        await h.Client.MutateAsync(a, d => { d["title"] = "first"; return d; });
        await h.Client.MutateAsync(b, d => { d["title"] = "second"; return d; });

        await h.Client.PushAsync();

        var rows = h.S.Db.Journal.OrderBy(j => j.Seq).ToList();
        rows.Select(r => r.Aggregate).Should().Equal(a.Value, b.Value);
        rows.Select(r => r.OpId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Tombstone_removes_replica()
    {
        await using var h = CreateHost();
        var wo = await h.SeedServer("doomed");
        await h.Client.PullAsync();
        var agg = $"wo/{wo.Id}";
        (await h.Store.GetReplicaAsync(agg)).Should().NotBeNull();

        h.S.Db.Orders.Remove(wo);
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAsync();

        (await h.Store.GetReplicaAsync(agg)).Should().BeNull();
    }

    [Fact]
    public async Task Scope_migrated_aggregate_reaches_new_scope_device()
    {
        await using var h = CreateHost();
        // The device sees only the destination scope — the migration row is
        // the first row it can ever receive for the aggregate.
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        var wo = await h.SeedServer("migrating", dept: "a");
        wo.Dept = "b";
        await h.S.Db.SaveChangesAsync();

        await h.Client.PullAllAsync();

        var doc = JsonNode.Parse(
            (await h.Store.GetReplicaAsync($"wo/{wo.Id}"))!.Doc)!;
        doc["title"]!.GetValue<string>().Should().Be("migrating");
        doc["dept"]!.GetValue<string>().Should().Be("b");
        (await h.Store.GetConflictsAsync()).Should().BeEmpty(
            "the journaled snapshot replays whole — no repair needed");
    }

    [Fact]
    public async Task Old_scope_device_drops_migrated_aggregate()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        var wo = await h.SeedServer("migrating", dept: "a");
        await h.Client.PullAllAsync();
        (await h.Store.GetReplicaAsync($"wo/{wo.Id}")).Should().NotBeNull();

        wo.Dept = "b";
        await h.S.Db.SaveChangesAsync();
        await h.Client.PullAllAsync();

        (await h.Store.GetReplicaAsync($"wo/{wo.Id}")).Should().BeNull(
            "the old-scope tombstone drops the stale replica");
    }

    [Fact]
    public async Task Permanently_broken_op_goes_terminal_and_pull_completes()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/b" }, FieldWhitelist.All);
        // Legacy-style journal (pre-fix): the mid-history diff under dept/b
        // has no reachable base — replaying the scope can never apply it.
        var agg = $"wo/{Guid.NewGuid()}";
        h.S.Db.Journal.AddRange(
            Row(agg, 1, "dept/a",
                new PatchOp { Op = PatchOp.Add, Path = "",
                    Value = new JsonObject { ["title"] = "seed" } }),
            Row(agg, 2, "dept/b",
                new PatchOp { Op = PatchOp.Replace, Path = "/ship/id", Value = "moved" }));
        await h.S.Db.SaveChangesAsync();

        // Drain + 3 repair rounds: the op keeps failing, the queue dedupes to
        // one row, and the pull still returns — bounded, not a 300s spin.
        await h.Client.PullAllAsync();

        var conflict = (await h.Store.GetConflictsAsync()).Should().ContainSingle()
            .Subject;
        conflict.State.Should().Be(ClientConflictStates.RepairFailed);
        conflict.Attempts.Should().BeGreaterThan(3);
        (await h.Store.GetReplicaAsync(agg)).Should().BeNull(
            "the op never applied — the replica stays absent/divergent");
        (await h.Store.GetUncoveredScopesAsync()).Should().BeEmpty(
            "a terminal op must not hold its scope's coverage flag hostage");

        // A later resync re-delivers the op — the poison-pill skips it
        // outright: no new failure, no new repair request, drain completes.
        await h.Client.ResyncScopeAsync("dept/b");
        var after = (await h.Store.GetConflictsAsync()).Should().ContainSingle().Subject;
        after.Seq.Should().Be(conflict.Seq);
        after.Attempts.Should().Be(conflict.Attempts, "skipped ops don't fail again");
        (await h.Store.GetUncoveredScopesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Repair_resync_is_requested_once_per_drain()
    {
        await using var h = CreateHost();
        h.S.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        await h.SeedServer("wo", dept: "a");
        await h.Client.PullAllAsync();

        var transport = new CountingTransport(new LoopbackTransport(h.S));
        var client = new SyncClient(h.Store, transport) { Device = "dev-1" };
        await client.ResyncScopeAsync("dept/a");

        // The drain rewinds below the page, so it takes several pulls — but
        // the resync floor must be requested once: the server re-emits it on
        // every request carrying pull.Resync, and re-answering would
        // ping-pong the cursor forever.
        transport.Pulls.Should().HaveCountGreaterThan(1);
        transport.Pulls[0].Resync.Should().NotBeNullOrEmpty();
        transport.Pulls.Skip(1).Should().OnlyContain(p => p.Resync == null || p.Resync.Count == 0);
    }

    [Fact]
    public async Task Stalled_pull_fails_fast_instead_of_spinning()
    {
        await using var h = CreateHost();
        var transport = new StuckTransport();
        var client = new SyncClient(h.Store, transport) { Device = "dev-1" };

        await Assert.ThrowsAsync<SyncPullStuckException>(() => client.PullAllAsync());
        transport.Pulls.Should().BeLessThanOrEqualTo(6,
            "the drain bound stops a no-progress pull long before any timeout");
    }

    private static SyncJournalEntry Row(string agg, long seq, string scope,
        PatchOp op) => new()
    {
        Tenant = "t1",
        Aggregate = agg,
        AggregateSeq = seq,
        Kind = SyncJournalKind.Data,
        Scope = scope,
        Diff = System.Text.Json.JsonSerializer.Serialize(new[] { op },
            SyncMessageSerializer.Options),
        Created = DateTimeOffset.UtcNow,
    };

    /// <summary>Transport spy — counts pulls and records which carried
    /// resync requests.</summary>
    private sealed class CountingTransport(ISyncTransport inner) : ISyncTransport
    {
        public List<SyncPullMessage> Pulls { get; } = [];
        public Task<SyncPageMessage> PullAsync(SyncPullMessage pull, CancellationToken ct = default)
        {
            Pulls.Add(pull);
            return inner.PullAsync(pull, ct);
        }
        public Task<SyncResultMessage> PushAsync(SyncPushMessage push, CancellationToken ct = default) =>
            inner.PushAsync(push, ct);
    }

    /// <summary>Never advances — the drain bound must fire.</summary>
    private sealed class StuckTransport : ISyncTransport
    {
        public int Pulls;
        public Task<SyncPageMessage> PullAsync(SyncPullMessage pull, CancellationToken ct = default)
        {
            Pulls++;
            return Task.FromResult(new SyncPageMessage
            {
                Profile = pull.Profile,
                From = pull.Cursor,
                To = pull.Cursor,
                Last = false,
            });
        }
        public Task<SyncResultMessage> PushAsync(SyncPushMessage push, CancellationToken ct = default) =>
            Task.FromResult(new SyncResultMessage());
    }
}
