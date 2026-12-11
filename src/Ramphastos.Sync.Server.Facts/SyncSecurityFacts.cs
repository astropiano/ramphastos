using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;
using Xunit;

namespace Ramphastos.Sync.Server.Facts;

/// <summary>
/// Security pass (DS6): capability grants carry expiry and device binding —
/// the pull engine is the enforcement point; an expired or foreign-device
/// grant never leaves the server.
/// </summary>
public abstract class SyncSecurityFactsBase
{
    protected abstract ServerHost CreateHost();

    private static void PostGrant(ServerScope s, JsonObject meta)
    {
        s.Capture.PostCapability(new CapabilityOp
        {
            Op = CapabilityOpKind.Grant, Scope = "dept/x", Meta = meta,
        });
    }

    [SkippableFact]
    public async Task Expired_grant_is_not_delivered()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();

        PostGrant(s, new JsonObject
        {
            ["expires"] = DateTimeOffset.UtcNow.AddDays(-1).ToString("O"),
        });
        PostGrant(s, new JsonObject
        {
            ["expires"] = DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
        });
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1" });
        page.Capability.Where(c => c.Op == CapabilityOpKind.Grant)
            .Should().ContainSingle(
                "the expired grant was skipped; the live one delivered");
        (await s.Db.Cursors.SingleAsync()).LastSeq.Should().Be(2,
            "the expired row still advances the cursor — it's skipped, not lost");
    }

    [SkippableFact]
    public async Task Device_bound_grant_reaches_only_that_device()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();

        PostGrant(s, new JsonObject { ["device"] = "dev-2" });
        PostGrant(s, new JsonObject { ["device"] = "dev-1" });
        PostGrant(s, null!); // unbound → every device
        await s.Db.SaveChangesAsync();

        var for1 = await s.Pull.PullAsync(new SyncPullMessage { Device = "dev-1" });
        for1.Capability.Where(c => c.Op == CapabilityOpKind.Grant)
            .Should().HaveCount(2, "dev-1 gets its own + the unbound grant");

        var for2 = await s.Pull.PullAsync(new SyncPullMessage { Device = "dev-2" });
        for2.Capability.Where(c => c.Op == CapabilityOpKind.Grant)
            .Should().HaveCount(2, "dev-2 gets its own + the unbound grant");
    }

    [SkippableFact]
    public async Task Cursor_and_expiry_do_not_lose_the_page()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Db.Orders.Add(new WorkOrder { Title = "data" });
        PostGrant(s, new JsonObject
        {
            ["expires"] = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O"),
        });
        await s.Db.SaveChangesAsync();

        // Expired capability + a data row: page delivers the data op cleanly.
        var page = await s.Pull.PullAsync(new SyncPullMessage { Device = "d1" });
        page.Capability.Where(c => c.Op != CapabilityOpKind.ProfileBump)
            .Should().BeEmpty();
        page.Ops.Should().ContainSingle();
        page.Last.Should().BeTrue();
    }

    [SkippableFact]
    public async Task Resync_request_emits_floor_for_visible_scopes_only()
    {
        await using var h = CreateHost();
        await using var s = h.Scope();
        s.Profiles.Profile = new SyncProfile(1,
            new HashSet<string> { "dept/a" }, FieldWhitelist.All);
        s.Db.Orders.AddRange(
            new WorkOrder { Title = "w", Dept = "a" },
            new WorkOrder { Title = "hidden", Dept = "hidden" });
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(new SyncPullMessage
        {
            Device = "d1",
            Resync = ["dept/a", "dept/hidden"],
        });
        var caps = page.Capability.Where(c => c.Op == CapabilityOpKind.Resync).ToList();
        caps.Should().ContainSingle(c => c.Scope == "dept/a");
        caps.Should().NotContain(c => c.Scope == "dept/hidden",
            "repair requests are rights-filtered like every other delivery");
        caps[0].Meta!["from_seq"]!.GetValue<long>().Should().Be(0);
    }
}

/// <summary>Runs the suite on SQLite — always available.</summary>
public class SqliteSyncSecurityFacts : SyncSecurityFactsBase, IAsyncDisposable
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
public class PgSyncSecurityFacts : SyncSecurityFactsBase, IAsyncLifetime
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
