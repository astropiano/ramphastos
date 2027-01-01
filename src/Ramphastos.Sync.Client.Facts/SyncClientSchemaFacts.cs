using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ramphastos.Sync.Client.Facts;

/// <summary>
/// Store-migration facts: EnsureAsync brings every historical client-store
/// shape to <see cref="SyncClientSchema.Version"/> without a wipe — the
/// ship-side "no such column" failure mode.
/// </summary>
public class SyncClientSchemaFacts : IAsyncLifetime
{
    private SqliteConnection? _conn;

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

    private SyncClientDb Db() => new(new DbContextOptionsBuilder<SyncClientDb>()
        .UseSqlite(_conn!).Options);

    private async Task<List<string>> Columns(string table)
    {
        var cols = new List<string>();
        await using var cmd = _conn!.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) cols.Add(r.GetString(1));
        return cols;
    }

    private async Task<int> UserVersion()
    {
        await using var cmd = _conn!.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Fresh_store_gets_current_schema_and_version()
    {
        var db = Db();
        await SyncClientSchema.EnsureAsync(db);

        Assert.Equal(SyncClientSchema.Version, await UserVersion());
        foreach (var (table, col) in new[]
        {
            ("client_conflicts", "Seq"), ("client_conflicts", "Attempts"),
            ("client_conflicts", "OpSeq"), ("client_conflicts", "Outcome"),
            ("client_conflicts", "ServerId"),
            ("client_sync_state", "UncoveredScopes"),
            ("client_sync_state", "ContractSeq"),
        })
            Assert.Contains(col, await Columns(table));
        await db.DisposeAsync();
    }

    [Fact]
    public async Task V1_store_migrates_preserving_rows()
    {
        // Literal v1 schema (39b1962): conflicts keyed by Id — no Seq/Outcome/
        // ServerId/OpSeq/Attempts; state without UncoveredScopes/ContractSeq.
        await using var cmd = _conn!.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE client_replicas (
                "Aggregate" TEXT NOT NULL PRIMARY KEY, "BaseSeq" INTEGER NOT NULL,
                "Scope" TEXT NULL, "Doc" TEXT NOT NULL, "Updated" TEXT NOT NULL);
            CREATE TABLE client_outbox (
                "Seq" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "OpId" TEXT NOT NULL, "Aggregate" TEXT NOT NULL,
                "BaseSeq" INTEGER NOT NULL, "GroupId" TEXT NULL,
                "Diff" TEXT NOT NULL, "Queued" TEXT NOT NULL);
            CREATE TABLE client_sync_state (
                "Id" TEXT NOT NULL PRIMARY KEY, "CursorSeq" INTEGER NOT NULL,
                "ProfileVersion" INTEGER NOT NULL, "Scopes" TEXT NOT NULL);
            CREATE TABLE client_conflicts (
                "Id" TEXT NOT NULL PRIMARY KEY, "OpId" TEXT NOT NULL,
                "Aggregate" TEXT NOT NULL, "ClientDiff" TEXT NOT NULL,
                "ServerDiff" TEXT NULL, "State" TEXT NOT NULL,
                "Reason" TEXT NULL, "Created" TEXT NOT NULL);
            INSERT INTO client_conflicts (Id, OpId, Aggregate, ClientDiff, ServerDiff,
                State, Reason, Created) VALUES
                ('a1b2c3d4-e5f6-7890-abcd-ef1234567890', 'c-op-1', 'wo/x', '[]',
                 '[{"op":"replace","path":"/qty","value":3}]', 'conflicted',
                 'diverged', '2026-12-20T10:00:00+00:00');
            INSERT INTO client_sync_state (Id, CursorSeq, ProfileVersion, Scopes)
                VALUES ('default', 42, 3, '["obj/a","obj/b"]');
            INSERT INTO client_replicas (Aggregate, BaseSeq, Scope, Doc, Updated) VALUES
                ('wo/x', 7, 'obj/a', '{"title":"kept"}', '2026-12-20T10:00:00+00:00');
            """;
        await cmd.ExecuteNonQueryAsync();

        var db = Db();
        await SyncClientSchema.EnsureAsync(db);

        Assert.Equal(SyncClientSchema.Version, await UserVersion());
        foreach (var col in new[] { "Seq", "Outcome", "ServerId", "OpSeq", "Attempts" })
            Assert.Contains(col, await Columns("client_conflicts"));
        foreach (var col in new[] { "UncoveredScopes", "ContractSeq" })
            Assert.Contains(col, await Columns("client_sync_state"));

        // Rows survive: the conflict reads back through the real store, the
        // cursor keeps its position, the replica keeps its doc.
        var store = new EfSyncStore(db);
        var conflicts = await store.GetConflictsAsync();
        var c = Assert.Single(conflicts);
        Assert.Equal("c-op-1", c.OpId);
        Assert.Equal("conflicted", c.State);
        Assert.Equal(0, c.Attempts);
        Assert.Equal(42, await store.GetCursorAsync());
        var (version, scopes) = await store.GetProfileAsync();
        Assert.Equal(3, version);
        Assert.Equal(new HashSet<string> { "obj/a", "obj/b" }, scopes);
        var replica = await store.GetReplicaAsync("wo/x");
        Assert.NotNull(replica);
        Assert.Contains("kept", replica!.Doc);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Mid_version_store_gets_only_missing_columns()
    {
        // Post-f307712/pre-009b8fc shape: conflicts already Seq-keyed with
        // Outcome/ServerId, no OpSeq/Attempts; state has UncoveredScopes.
        await using var cmd = _conn!.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE client_replicas (
                "Aggregate" TEXT NOT NULL PRIMARY KEY, "BaseSeq" INTEGER NOT NULL,
                "Scope" TEXT NULL, "Doc" TEXT NOT NULL, "Updated" TEXT NOT NULL);
            CREATE TABLE client_outbox (
                "Seq" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "OpId" TEXT NOT NULL, "Aggregate" TEXT NOT NULL,
                "BaseSeq" INTEGER NOT NULL, "GroupId" TEXT NULL,
                "Diff" TEXT NOT NULL, "Queued" TEXT NOT NULL);
            CREATE TABLE client_sync_state (
                "Id" TEXT NOT NULL PRIMARY KEY, "CursorSeq" INTEGER NOT NULL,
                "ProfileVersion" INTEGER NOT NULL, "Scopes" TEXT NOT NULL,
                "UncoveredScopes" TEXT NOT NULL DEFAULT '[]');
            CREATE TABLE client_conflicts (
                "Seq" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "Id" TEXT NOT NULL, "OpId" TEXT NOT NULL, "Aggregate" TEXT NOT NULL,
                "ClientDiff" TEXT NOT NULL, "ServerDiff" TEXT NULL,
                "State" TEXT NOT NULL, "Reason" TEXT NULL, "Outcome" TEXT NULL,
                "ServerId" TEXT NULL, "Created" TEXT NOT NULL);
            INSERT INTO client_conflicts (Id, OpId, Aggregate, ClientDiff, ServerDiff,
                State, Reason, Outcome, ServerId, Created) VALUES
                ('b2c3d4e5-f6a7-8901-bcde-f12345678901', 'c-op-9', 'wo/y', '[]', NULL,
                 'resolved', 'won', 'theirs', 'srv-1', '2026-12-26T10:00:00+00:00');
            """;
        await cmd.ExecuteNonQueryAsync();

        var db = Db();
        await SyncClientSchema.EnsureAsync(db);

        Assert.Equal(SyncClientSchema.Version, await UserVersion());
        var store = new EfSyncStore(db);
        var c = Assert.Single(await store.GetConflictsAsync());
        Assert.Equal("c-op-9", c.OpId);
        Assert.Equal("theirs", c.Outcome);
        Assert.Equal("srv-1", c.ServerId);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Ensure_is_idempotent()
    {
        var db = Db();
        await SyncClientSchema.EnsureAsync(db);
        await SyncClientSchema.EnsureAsync(db);
        Assert.Equal(SyncClientSchema.Version, await UserVersion());
        await db.DisposeAsync();
    }
}
