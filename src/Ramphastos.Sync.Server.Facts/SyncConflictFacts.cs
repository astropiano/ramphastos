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
/// HITL conflict lifecycle (impl spec §2.4): open → claimed → resolved for all
/// three modes, mandatory reason, resolution-as-journal-op reaching the losing
/// client, re-push returning the resolution pointer, resolver rights.
/// </summary>
public abstract class SyncConflictFactsBase
{
    protected abstract ServerHost CreateHost();

    private static PatchOp Replace(string path, object? value) =>
        new() { Op = PatchOp.Replace, Path = path, Value = JsonValue.Create(value) };

    /// <summary>Seed a WorkOrder (agg seq 1), mutate it server-side (seq 2),
    /// then push a divergent client op on base 1 → an open conflict record.</summary>
    private static async Task<(WorkOrder Wo, SyncConflictEntry Conflict)> Diverge(ServerScope s)
    {
        var wo = new WorkOrder { Title = "seed" };
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();

        wo.Title = "server";
        await s.Db.SaveChangesAsync();

        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "dev-1",
            Ops =
            [
                new PushOp
                {
                    Id = "op-1", Agg = $"wo/{wo.Id}", Base = 1,
                    Diff = [Replace("/title", "client")],
                },
            ],
        });
        result.Conflicts.Should().ContainSingle();
        return (wo, await s.Db.Conflicts.SingleAsync());
    }

    [SkippableFact]
    public async Task Claim_release_resolve_lifecycle()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (_, conflict) = await Diverge(s);

        var claimed = await s.Conflicts.ClaimAsync(conflict.Id);
        claimed.State.Should().Be(SyncConflictStates.Claimed);
        claimed.ClaimedBy.Should().Be("u1");

        var released = await s.Conflicts.ReleaseAsync(conflict.Id);
        released.State.Should().Be(SyncConflictStates.Open);
        released.ClaimedBy.Should().BeNull();

        var resolved = await s.Conflicts.ResolveAsync(
            conflict.Id, SyncResolutionMode.Theirs, null, "server value wins");
        resolved.State.Should().Be(SyncConflictStates.Resolved);
        resolved.ResolutionMode.Should().Be("theirs");
        resolved.Reason.Should().Be("server value wins");
        resolved.ResolvedBy.Should().Be("u1");
        resolved.ResolvedAt.Should().NotBeNull();

        // History is an immutable audit trail.
        resolved.History.Should().Contain("\"claimed\"").And.Contain("\"resolved\"");
    }

    [SkippableFact]
    public async Task Resolve_requires_reason()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (_, conflict) = await Diverge(s);

        var act = () => s.Conflicts.ResolveAsync(
            conflict.Id, SyncResolutionMode.Theirs, null, "  ");
        await act.Should().ThrowAsync<SyncConflictException>()
            .Where(e => e.Code == "bad-request");
    }

    [SkippableFact]
    public async Task Claimed_by_other_blocks_release_and_resolve()
    {
        await using var h = CreateHost();
        await using var s2 = h.Scope(user: "u2");
        var (_, conflict) = await Diverge(s2);
        await s2.Conflicts.ClaimAsync(conflict.Id);

        await using var s1 = h.Scope(user: "u1");
        (await FluentActions.Awaiting(() => s1.Conflicts.ReleaseAsync(conflict.Id))
            .Should().ThrowAsync<SyncConflictException>())
            .Which.Code.Should().Be("forbidden");
        (await FluentActions.Awaiting(() => s1.Conflicts.ResolveAsync(
                conflict.Id, SyncResolutionMode.Theirs, null, "nope"))
            .Should().ThrowAsync<SyncConflictException>())
            .Which.Code.Should().Be("conflict-state");
    }

    [SkippableFact]
    public async Task Resolve_theirs_declines_client_diff()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (wo, conflict) = await Diverge(s);

        await s.Conflicts.ResolveAsync(conflict.Id, SyncResolutionMode.Theirs,
            null, "declined");

        (await s.Db.Orders.FindAsync(wo.Id))!.Title.Should().Be("server",
            "the server state stands");
        var doc = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}");
        doc["title"]!.GetValue<string>().Should().Be("server");

        // Only the resolution marker joined the journal — no data effect row.
        var rows = await s.Db.Journal.Where(j => j.Aggregate == $"wo/{wo.Id}")
            .OrderBy(j => j.Seq).ToListAsync();
        rows[^1].Kind.Should().Be(SyncJournalKind.Resolution);
        rows.Should().NotContain(r => r.OpId == $"resolve:{conflict.Id:N}");
    }

    [SkippableFact]
    public async Task Resolve_ours_applies_client_diff_through_intake()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (wo, conflict) = await Diverge(s);

        await s.Conflicts.ResolveAsync(conflict.Id, SyncResolutionMode.Ours,
            null, "client was right");

        (await s.Db.Orders.FindAsync(wo.Id))!.Title.Should().Be("client",
            "the resolver applied the client's diff through the intake handler");
        var doc = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}");
        doc["title"]!.GetValue<string>().Should().Be("client");

        var rows = await s.Db.Journal.Where(j => j.Aggregate == $"wo/{wo.Id}")
            .OrderBy(j => j.Seq).ToListAsync();
        rows[^2].Kind.Should().Be(SyncJournalKind.Data, "the effect is a real journal op");
        rows[^2].OpId.Should().Be($"resolve:{conflict.Id:N}");
        rows[^1].Kind.Should().Be(SyncJournalKind.Resolution);
    }

    [SkippableFact]
    public async Task Resolve_merge_applies_resolver_diff()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (wo, conflict) = await Diverge(s);

        await s.Conflicts.ResolveAsync(conflict.Id, SyncResolutionMode.Merge,
            [Replace("/title", "merged")], "picked a middle ground");

        var doc = await s.Store.ReplayAsync("t1", $"wo/{wo.Id}");
        doc["title"]!.GetValue<string>().Should().Be("merged");
        (await s.Db.Conflicts.SingleAsync(c => c.Id == conflict.Id))!.ResolutionDiff
            .Should().Contain("merged");

        var act = () => s.Conflicts.ResolveAsync(Guid.NewGuid(),
            SyncResolutionMode.Merge, null, "x");
        await act.Should().ThrowAsync<SyncConflictException>()
            .Where(e => e.Code == "not-found");
    }

    [SkippableFact]
    public async Task Resolver_rights_are_enforced()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (_, conflict) = await Diverge(s);

        s.Policy.Allow = false;
        var act = () => s.Conflicts.ResolveAsync(
            conflict.Id, SyncResolutionMode.Theirs, null, "no rights");
        await act.Should().ThrowAsync<SyncConflictException>()
            .Where(e => e.Code == "forbidden");
        s.Policy.Allow = true;
    }

    [SkippableFact]
    public async Task Get_returns_record_with_three_pane_docs()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (_, conflict) = await Diverge(s);

        var view = await s.Conflicts.GetAsync(conflict.Id);
        view.Record.OpId.Should().Be("op-1");
        view.Base["title"]!.GetValue<string>().Should().Be("seed");
        view.Ours["title"]!.GetValue<string>().Should().Be("client");
        view.Theirs["title"]!.GetValue<string>().Should().Be("server");

        (await s.Conflicts.ListAsync(state: "open")).Should().ContainSingle();
        (await s.Conflicts.ListAsync(state: "resolved")).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Open_conflict_wire_carries_its_cause()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var wo = new WorkOrder { Title = "seed" };
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();

        s.Handler.On = _ => new IntakeVerdict.Reject(
            "profile has no write right for scope 'obj/4412'");
        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "dev-1",
            Ops =
            [
                new PushOp
                {
                    Id = "op-1", Agg = $"wo/{wo.Id}", Base = 1,
                    Diff = [Replace("/title", "client")],
                },
            ],
        });
        var wire = result.Conflicts.Should().ContainSingle().Subject;
        wire.State.Should().Be("open");
        wire.Reason.Should().BeNull("open records carry the cause, not a resolution reason");
        wire.Cause.Should().Be("profile has no write right for scope 'obj/4412'",
            "the conflicting device needs to tell a rights rejection from real divergence");
        (await s.Db.Conflicts.SingleAsync()).Cause.Should()
            .Be("profile has no write right for scope 'obj/4412'",
                "the entity keeps the cause after resolution overwrites Reason");
    }

    [SkippableFact]
    public async Task Resolution_row_reaches_the_losing_client_pull()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (wo, conflict) = await Diverge(s);
        await s.Conflicts.ResolveAsync(conflict.Id, SyncResolutionMode.Theirs,
            null, "declined politely");

        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "dev-1" });
        var op = page.Ops.Should().ContainSingle(o => o.Resolution != null).Subject;
        op.Agg.Should().Be($"wo/{wo.Id}");
        op.Resolution!.Op.Should().Be("op-1");
        op.Resolution.Mode.Should().Be("theirs");
        op.Resolution.Reason.Should().Be("declined politely");
    }

    [SkippableFact]
    public async Task Repush_of_resolved_op_returns_pointer_not_second_conflict()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        var (wo, conflict) = await Diverge(s);
        await s.Conflicts.ResolveAsync(conflict.Id, SyncResolutionMode.Theirs,
            null, "declined");

        var repush = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "dev-1",
            Ops =
            [
                new PushOp
                {
                    Id = "op-1", Agg = $"wo/{wo.Id}", Base = 1,
                    Diff = [Replace("/title", "client")],
                },
            ],
        });
        var wire = repush.Conflicts.Should().ContainSingle().Subject;
        wire.Id.Should().Be(conflict.Id.ToString("N"));
        wire.State.Should().Be("resolved");
        wire.Mode.Should().Be("theirs");
        wire.Reason.Should().Be("declined");
        (await s.Db.Conflicts.CountAsync()).Should().Be(1,
            "no second conflict was recorded");
    }
}

/// <summary>Runs the suite on SQLite — always available.</summary>
public class SqliteSyncConflictFacts : SyncConflictFactsBase, IAsyncDisposable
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
public class PgSyncConflictFacts : SyncConflictFactsBase, IAsyncLifetime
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
