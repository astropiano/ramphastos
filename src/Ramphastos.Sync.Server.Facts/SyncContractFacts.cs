using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ramphastos.Patch;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.Protocol;
using Xunit;

namespace Ramphastos.Sync.Server.Facts;

/// <summary>
/// Contract-epoch facts: journal rows carry the manifest stamp, pulls
/// restamp too-new history as snapshots, intake refuses stale-epoch writes.
/// </summary>
public class SyncContractFacts : IAsyncLifetime
{
    private SqliteConnection? _conn;
    private readonly TestContractClock _clock = new();
    private readonly TestContractMigrator _migrator = new();

    public Task InitializeAsync()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_conn is not null) await _conn.DisposeAsync();
    }

    private ServerHost Host() => ServerHost.Create(
        o => o.UseSqlite(_conn!),
        services =>
        {
            services.AddSingleton<ISyncContractClock>(_clock);
            services.AddSingleton<IContractMigrator>(_migrator);
            // PullEngine + pipeline take them as optional ctor deps — concrete
            // type registration lets DI inject the optional params.
            services.AddSingleton(_migrator);
        });

    private static SyncPullMessage Pull(long? contractSeq) => new()
    {
        Device = "dev-1",
        Cursor = 0,
        ContractSeq = contractSeq,
    };

    [Fact]
    public async Task Journal_rows_carry_the_clock_stamp()
    {
        _clock.Seq = 7;
        await using var s = Host().Scope();
        s.Db.Orders.Add(new WorkOrder { Title = "wo" });
        await s.Db.SaveChangesAsync();

        Assert.Equal(7, s.Db.Journal.Single().ContractSeq);
    }

    [Fact]
    public async Task No_clock_means_no_stamps()
    {
        await using var s = ServerHost.Create(o => o.UseSqlite(_conn!)).Scope();
        s.Db.Orders.Add(new WorkOrder { Title = "wo" });
        await s.Db.SaveChangesAsync();

        Assert.Null(s.Db.Journal.Single().ContractSeq);
    }

    [Fact]
    public async Task Pull_at_current_epoch_delivers_stamped_diffs()
    {
        _clock.Seq = 7;
        await using var s = Host().Scope();
        var wo = new WorkOrder { Title = "wo" };
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(Pull(7));
        var op = Assert.Single(page.Ops);
        Assert.Equal(7, op.ContractSeq);
        Assert.Equal(PatchOp.Add, op.Diff[0].Op);
    }

    [Fact]
    public async Task Pull_behind_epoch_gets_restamped_snapshot()
    {
        _clock.Seq = 7;
        await using var s = Host().Scope();
        var wo = new WorkOrder { Title = "wo" };
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();
        // A second row at the same epoch — both fold into the snapshot.
        wo.Title = "wo-renamed";
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(Pull(5));
        var op = Assert.Single(page.Ops);
        Assert.Equal($"wo/{wo.Id}", op.Agg);
        // One add "" snapshot folding both journal rows, stamped at the
        // row's epoch — the client applies it self-contained.
        var add = Assert.Single(op.Diff);
        Assert.Equal(PatchOp.Add, add.Op);
        Assert.Equal("", add.Path);
        Assert.Equal("wo-renamed", add.Value!["title"]!.GetValue<string>());
        Assert.Equal(7, op.ContractSeq);
        Assert.Equal(2, op.Seq); // positioned at the last folded row
        Assert.Single(_migrator.Calls);
    }

    [Fact]
    public async Task Migrator_normalizes_the_snapshot()
    {
        _clock.Seq = 7;
        _migrator.On = (_, doc, _) =>
        {
            doc["migrated"] = true;
            return doc;
        };
        await using var s = Host().Scope();
        s.Db.Orders.Add(new WorkOrder { Title = "wo" });
        await s.Db.SaveChangesAsync();

        var page = await s.Pull.PullAsync(Pull(5));
        var doc = (JsonObject)Assert.Single(page.Ops).Diff[0].Value!;
        Assert.True(doc["migrated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unmanaged_client_pulls_diffs_as_journaled()
    {
        _clock.Seq = 7;
        await using var s = Host().Scope();
        var wo = new WorkOrder { Title = "wo" };
        s.Db.Orders.Add(wo);
        await s.Db.SaveChangesAsync();
        wo.Title = "wo-renamed";
        await s.Db.SaveChangesAsync();

        // pull.ContractSeq null → no epoch negotiation → plain journal diffs.
        var page = await s.Pull.PullAsync(Pull(null));
        Assert.Equal(2, page.Ops.Count);
        Assert.Empty(_migrator.Calls);
    }

    [Fact]
    public async Task Stale_epoch_push_is_refused_not_merged()
    {
        _clock.Seq = 7;
        await using var s = Host().Scope();
        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "dev-1",
            Ops =
            [
                new PushOp
                {
                    Id = "c-stale-1",
                    Agg = $"wo/{Guid.NewGuid()}",
                    Base = 0,
                    Diff = [new PatchOp { Op = PatchOp.Add, Path = "",
                        Value = new JsonObject { ["title"] = "wo" } }],
                    ContractSeq = 5,
                },
            ],
        });

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("c-stale-1", conflict.Op);
        Assert.Contains("contract-upgrade-required", conflict.Cause);
        Assert.Empty(result.Acks);
        Assert.Empty(s.Db.Journal); // nothing journaled for the refused op
    }

    [Fact]
    public async Task Current_epoch_and_unmanaged_pushes_pass()
    {
        _clock.Seq = 7;
        await using var s = Host().Scope();
        var result = await s.Intake.PushAsync(new SyncPushMessage
        {
            Device = "dev-1",
            Ops =
            [
                new PushOp
                {
                    Id = "c-ok-1", Agg = $"wo/{Guid.NewGuid()}", Base = 0,
                    Diff = [new PatchOp { Op = PatchOp.Add, Path = "",
                        Value = new JsonObject { ["title"] = "a" } }],
                    ContractSeq = 7,
                },
                new PushOp
                {
                    Id = "c-ok-2", Agg = $"wo/{Guid.NewGuid()}", Base = 0,
                    Diff = [new PatchOp { Op = PatchOp.Add, Path = "",
                        Value = new JsonObject { ["title"] = "b" } }],
                },
            ],
        });

        Assert.Equal(2, result.Acks.Count);
        Assert.Empty(result.Conflicts);
        // The journaled rows carry the server's stamp, not the client's.
        Assert.All(s.Db.Journal, j => Assert.Equal(7, j.ContractSeq));
    }
}
