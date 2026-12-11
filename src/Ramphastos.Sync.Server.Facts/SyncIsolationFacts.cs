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
/// Tenant-isolation suite (DS6): alpha and beta must never cross — journal
/// pages, cursors, conflicts, blobs, and replay all stay inside the tenant.
/// </summary>
public abstract class SyncIsolationFactsBase
{
    protected abstract ServerHost CreateHost();

    private static PatchOp Replace(string path, object? value) =>
        new() { Op = PatchOp.Replace, Path = path, Value = JsonValue.Create(value) };

    [SkippableFact]
    public async Task Journal_pages_never_cross_tenants()
    {
        await using var h = CreateHost();
        await using var a = h.Scope(tenant: "alpha");
        await using var b = h.Scope(tenant: "beta");

        a.Db.Orders.Add(new WorkOrder { Title = "alpha-wo" });
        await a.Db.SaveChangesAsync();
        b.Db.Orders.Add(new WorkOrder { Title = "beta-wo" });
        await b.Db.SaveChangesAsync();

        var pageA = await a.Pull.PullAsync(new SyncPullMessage { Device = "d" });
        var pageB = await b.Pull.PullAsync(new SyncPullMessage { Device = "d" });

        pageA.Ops.Should().ContainSingle();
        pageA.Ops[0].Diff[0].Value!.ToJsonString().Should().Contain("alpha-wo");
        pageB.Ops.Should().ContainSingle();
        pageB.Ops[0].Diff[0].Value!.ToJsonString().Should().Contain("beta-wo");
    }

    [SkippableFact]
    public async Task Cursors_are_per_tenant_device_profile()
    {
        await using var h = CreateHost();
        await using var a = h.Scope(tenant: "alpha");
        await using var b = h.Scope(tenant: "beta");

        a.Db.Orders.Add(new WorkOrder { Title = "a" });
        await a.Db.SaveChangesAsync();
        await a.Pull.PullAsync(new SyncPullMessage { Device = "d1" });
        await b.Pull.PullAsync(new SyncPullMessage { Device = "d1" });

        var cursors = await a.Db.Cursors.ToListAsync();
        cursors.Should().HaveCount(2);
        cursors.Single(c => c.Tenant == "alpha").LastSeq.Should().Be(1);
        cursors.Single(c => c.Tenant == "beta").LastSeq.Should().Be(0,
            "beta's device pulled nothing — its cursor stays at the start");
    }

    [SkippableFact]
    public async Task Push_and_conflicts_stay_in_tenant()
    {
        await using var h = CreateHost();
        await using var a = h.Scope(tenant: "alpha");
        await using var b = h.Scope(tenant: "beta");

        var agg = $"wo/{Guid.NewGuid()}";
        var push = new SyncPushMessage
        {
            Device = "d",
            Ops = [new PushOp { Id = "op-1", Agg = agg, Base = 0, Diff = [Replace("/title", "x")] }],
        };
        await a.Intake.PushAsync(push);
        await b.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d",
            Ops = [new PushOp { Id = "op-1", Agg = agg, Base = 0, Diff = [Replace("/title", "y")] }],
        });

        // Same op id, two tenants: both applied, both journaled, no interference.
        (await a.Db.Journal.Where(j => j.Aggregate == agg).ToListAsync())
            .Should().ContainSingle(j => j.Tenant == "alpha");
        (await a.Db.Journal.Where(j => j.Aggregate == agg).ToListAsync())
            .Should().ContainSingle(j => j.Tenant == "beta");

        (await a.Store.ReplayAsync("alpha", agg))["title"]!.GetValue<string>().Should().Be("x");
        (await b.Store.ReplayAsync("beta", agg))["title"]!.GetValue<string>().Should().Be("y");

        // Conflict visibility is tenant-scoped: alpha's divergence is invisible
        // to beta's inbox even on the same aggregate key.
        await a.Intake.PushAsync(new SyncPushMessage
        {
            Device = "d",
            Ops = [new PushOp { Id = "op-2", Agg = agg, Base = 0, Diff = [Replace("/title", "stale")] }],
        });
        (await a.Conflicts.ListAsync()).Should().ContainSingle();
        (await b.Conflicts.ListAsync()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Blobs_are_tenant_scoped()
    {
        await using var h = CreateHost();
        await using var a = h.Scope(tenant: "alpha");
        await using var b = h.Scope(tenant: "beta");

        await a.Store.AppendBlobAsync("alpha", "blob-1", 0, "alpha-data"u8.ToArray(), default);
        await b.Store.AppendBlobAsync("beta", "blob-1", 0, "beta-data"u8.ToArray(), default);
        await a.Db.SaveChangesAsync();

        (await a.Store.GetBlobAsync("alpha", "blob-1", default))!.Data
            .Should().Equal("alpha-data"u8.ToArray());
        (await b.Store.GetBlobAsync("beta", "blob-1", default))!.Data
            .Should().Equal("beta-data"u8.ToArray());
        (await a.Store.GetBlobAsync("alpha", "other", default)).Should().BeNull();
    }

    [SkippableFact]
    public async Task Compaction_is_tenant_scoped()
    {
        await using var h = CreateHost();
        await using var a = h.Scope(tenant: "alpha");
        await using var b = h.Scope(tenant: "beta");

        var woA = new WorkOrder { Title = "a" };
        var woB = new WorkOrder { Title = "b" };
        a.Db.Orders.Add(woA);
        b.Db.Orders.Add(woB);
        await a.Db.SaveChangesAsync();
        await b.Db.SaveChangesAsync();

        // Compacting alpha's aggregate must not touch beta's.
        await a.Compactor.CompactAsync("alpha", $"wo/{woA.Id}");
        (await a.Db.Journal.CountAsync(j => j.Tenant == "alpha")).Should().Be(1);
        (await a.Db.Journal.CountAsync(j => j.Tenant == "beta")).Should().Be(1);

        // Same aggregate key in the other tenant — compact hits beta only.
        await b.Compactor.CompactAsync("beta", $"wo/{woA.Id}");
        (await a.Db.Journal.CountAsync(j => j.Tenant == "alpha"
            && j.Aggregate == $"wo/{woA.Id}")).Should().Be(1);
    }
}

/// <summary>Runs the suite on SQLite — always available.</summary>
public class SqliteSyncIsolationFacts : SyncIsolationFactsBase, IAsyncDisposable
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
public class PgSyncIsolationFacts : SyncIsolationFactsBase, IAsyncLifetime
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
