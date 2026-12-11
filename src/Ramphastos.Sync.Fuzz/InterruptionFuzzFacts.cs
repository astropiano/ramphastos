using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Sync.Client;
using Ramphastos.Sync.Client.Facts;
using Ramphastos.Sync.Core;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Server.Facts;
using Xunit;

namespace Ramphastos.Sync.Fuzz;

/// <summary>
/// Interruption fuzz (impl spec §2.2): seeded random kills at every store and
/// transport call — mid-page, mid-apply, mid-push, mid-ack. Invariants: the
/// journal holds each client op exactly once, the cursor never lies, outbox
/// drains to empty, and every replica converges byte-identical to the server
/// replay after the link heals.
/// </summary>
public class InterruptionFuzzFacts
{
    private const double KillRate = 0.12;
    private const int Steps = 150;

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    [InlineData(199)]
    public async Task Invariants_hold_under_random_kills(int seed)
    {
        var rng = new Random(seed);
        await using var serverConn = new SqliteConnection("Data Source=:memory:");
        await using var clientConn = new SqliteConnection("Data Source=:memory:");
        serverConn.Open();
        clientConn.Open();

        var server = ServerHost.Create(o => o.UseSqlite(serverConn));
        var s = server.Scope();

        var clientDb = new SyncClientDb(new DbContextOptionsBuilder<SyncClientDb>()
            .UseSqlite(clientConn).Options);
        await clientDb.Database.EnsureCreatedAsync();
        var inner = new EfSyncStore(clientDb); // assertions read the real store
        var store = new FuzzStore(inner, rng, KillRate);
        var client = new SyncClient(store,
            new FuzzTransport(new LoopbackTransport(s), rng, KillRate))
        { Device = "dev-1" };

        // Seed two server-side aggregates; a third is born client-side mid-run.
        var seeded = new List<WorkOrder>();
        for (var i = 0; i < 2; i++)
        {
            var wo = new WorkOrder { Title = $"wo-{i}", Qty = i };
            s.Db.Orders.Add(wo);
            seeded.Add(wo);
        }
        await s.Db.SaveChangesAsync();
        var clientBorn = $"wo/{Guid.NewGuid()}";
        var aggs = seeded.Select(w => $"wo/{w.Id}").Append(clientBorn).ToArray();

        for (var step = 0; step < Steps; step++)
        {
            var roll = rng.NextDouble();
            try
            {
                switch (roll)
                {
                    case < 0.35: // local mutation → outbox + optimistic view
                        var agg = new AggregateKey(aggs[rng.Next(aggs.Length)]);
                        await client.MutateAsync(agg, d =>
                        {
                            d["title"] = $"t-{rng.Next(1000)}";
                            if (rng.NextDouble() < 0.4) d["qty"] = rng.Next(100);
                            if (rng.NextDouble() < 0.2) d["note"] = $"n-{rng.Next(100)}";
                            return d;
                        });
                        break;
                    case < 0.60:
                        await client.PullAsync();
                        break;
                    case < 0.85:
                        await client.PushAsync();
                        break;
                    default: // server-side mutation → divergence + conflicts
                        var target = seeded[rng.Next(seeded.Count)];
                        target.Title = $"s-{rng.Next(1000)}";
                        await s.Db.SaveChangesAsync();
                        break;
                }
            }
            catch (FuzzKillException) { /* link death — the step's fate is unknown */ }
        }

        // The link heals: retry until push+pull completes cleanly.
        for (var i = 0; i < 1000; i++)
        {
            try { await client.SyncAsync(); break; }
            catch (FuzzKillException) { }
        }

        // Invariant 1: exactly-once — every client op id journaled at most once.
        var byOp = (await s.Db.Journal.Where(j => j.OpId != null).ToListAsync())
            .GroupBy(j => j.OpId);
        byOp.Should().OnlyContain(g => g.Count() == 1,
            "retries must not duplicate journal rows");

        // Invariant 2: outbox drained; no pending op left behind.
        (await inner.OutboxAsync()).Should().BeEmpty();

        // Invariant 3: every replica equals the server's journal replay.
        var replicas = await inner.GetReplicasAsync();
        replicas.Should().NotBeEmpty();
        foreach (var r in replicas)
        {
            var serverDoc = await s.Store.ReplayAsync("t1", r.Aggregate);
            JsonNode.DeepEquals(JsonNode.Parse(r.Doc), serverDoc).Should().BeTrue(
                $"replica {r.Aggregate} diverged from the server replay");
        }

        // Invariant 4: cursor reached the journal's head — nothing undelivered.
        var maxSeq = await s.Db.Journal.MaxAsync(j => (long?)j.Seq) ?? 0;
        (await inner.GetCursorAsync()).Should().Be(maxSeq);

        // Invariant 5: conflict queue entries carry a sane state.
        var known = new[]
        {
            ClientConflictStates.Conflicted, ClientConflictStates.InboundCollision,
            ClientConflictStates.Revoked, ClientConflictStates.Resolved,
        };
        (await inner.GetConflictsAsync()).Should().OnlyContain(c => known.Contains(c.State));

        await clientDb.DisposeAsync();
        await s.DisposeAsync();
        await server.DisposeAsync();
    }
}
