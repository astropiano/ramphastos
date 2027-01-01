using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.Server.Facts;
using Xunit;

namespace Ramphastos.Sync.Client.Facts;

/// <summary>
/// Client-side contract-epoch facts: newer-stamped diffs refuse loudly, the
/// manifest replica is exempt and advances the epoch, pushes carry the stamp.
/// </summary>
public class ContractEpochFacts : IAsyncLifetime
{
    private SqliteConnection? _serverConn;
    private SqliteConnection? _clientConn;
    private readonly TestContractClock _clock = new();

    public Task InitializeAsync()
    {
        _serverConn = new SqliteConnection("Data Source=:memory:");
        _clientConn = new SqliteConnection("Data Source=:memory:");
        _serverConn.Open();
        _clientConn.Open();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_clientConn is not null) await _clientConn.DisposeAsync();
        if (_serverConn is not null) await _serverConn.DisposeAsync();
    }

    private ClientHarness CreateHost(string? manifest = null) => ClientHarness.Create(
        o => o.UseSqlite(_serverConn!),
        o => o.UseSqlite(_clientConn!),
        contractManifest: manifest,
        serverServices: s => s.AddSingleton<ISyncContractClock>(_clock));

    /// <summary>Journal a stamped WorkOrder row through EF capture.</summary>
    private static async Task<WorkOrder> Seed(ServerScope s, string title,
        Action<WorkOrder>? mutate = null)
    {
        var wo = new WorkOrder { Title = title };
        mutate?.Invoke(wo);
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();
        return wo;
    }

    [Fact]
    public async Task Newer_stamped_delivery_fails_loudly_until_epoch_advances()
    {
        _clock.Seq = 7;
        var h = CreateHost();
        await h.Store.SetContractSeqAsync(5);
        await Seed(h.S, "wo");

        // The server restamps to a snapshot — but its stamp still exceeds the
        // client's epoch: honest refusal, never silent mis-application.
        var ex = await Assert.ThrowsAsync<ContractEpochException>(
            () => h.Client.PullAllAsync());
        Assert.Equal(7, ex.Stamped);
        Assert.Equal(5, ex.Known);
        await h.DisposeAsync();
    }

    [Fact]
    public async Task Manifest_replica_is_exempt_and_advances_the_epoch()
    {
        // Manifest at aggregate seq 2 → rows written after its bump stamp 2.
        _clock.Seq = 2;
        var manifest = new WorkOrder { Title = "manifest" };
        var h = CreateHost(manifest: $"wo/{manifest.Id}");
        h.S.Db.Orders.Add(manifest);
        await h.S.Db.SaveChangesAsync();
        manifest.Title = "manifest-v2";
        await h.S.Db.SaveChangesAsync();
        var wo = await Seed(h.S, "wo");

        await h.Store.SetContractSeqAsync(1);
        await h.Client.PullAllAsync();

        // The manifest applied despite its stamp exceeding the old epoch —
        // its BaseSeq advanced the store's epoch, and same-epoch diffs pass.
        Assert.Equal(2, await h.Store.GetContractSeqAsync());
        var view = await h.Client.GetAsync(new($"wo/{wo.Id}"));
        Assert.Equal("wo", view.Doc["title"]!.GetValue<string>());
        await h.DisposeAsync();
    }

    [Fact]
    public async Task Same_epoch_and_unmanaged_pulls_apply_normally()
    {
        _clock.Seq = 7;
        var h = CreateHost();
        await h.Store.SetContractSeqAsync(7);
        var wo = await Seed(h.S, "wo");

        await h.Client.PullAllAsync();
        var view = await h.Client.GetAsync(new($"wo/{wo.Id}"));
        Assert.Equal("wo", view.Doc["title"]!.GetValue<string>());
        await h.DisposeAsync();
    }

    [Fact]
    public async Task Stale_epoch_push_is_refused_current_epoch_accepted()
    {
        _clock.Seq = 7;
        var h = CreateHost();
        await h.Store.SetContractSeqAsync(5);

        await h.Client.MutateAsync(new($"wo/{Guid.NewGuid()}"),
            _ => new JsonObject { ["title"] = "stale" });
        var refused = await h.Client.PushAsync();
        var c = Assert.Single(refused.Conflicts);
        Assert.Contains("contract-upgrade-required", c.Cause);

        _clock.Seq = 5;
        await h.Client.MutateAsync(new($"wo/{Guid.NewGuid()}"),
            _ => new JsonObject { ["title"] = "ok" });
        var accepted = await h.Client.PushAsync();
        Assert.Single(accepted.Acks);
        Assert.Empty(accepted.Conflicts);
        await h.DisposeAsync();
    }
}
