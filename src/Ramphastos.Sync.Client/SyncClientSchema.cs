using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Ramphastos.Sync.Client;

/// <summary>
/// Client-store schema migrations — <c>PRAGMA user_version</c> tracked,
/// introspection-gated steps. Hosts call <see cref="EnsureAsync"/> instead of
/// <c>EnsureCreatedAsync</c>: a fresh store gets the current DDL, an existing
/// one gets the ordered upgrades — a ship-side schema change no longer means
/// wipe + full resync.
/// <para>Contract: steps are additive (new column, rebuilt table preserving
/// rows). A destructive store change is a deliberate wipe-and-resync release
/// note, not a step.</para>
/// </summary>
public static class SyncClientSchema
{
    /// <summary>Latest store schema version.</summary>
    public const int Version = 4;

    /// <summary>Bring the store to <see cref="Version"/> — create or upgrade.
    /// Works on <see cref="SyncClientDb"/> and on host contexts embedding the
    /// model via <see cref="SyncClientModelExtensions.AddSyncClient"/>.</summary>
    public static async Task EnsureAsync(DbContext db, CancellationToken ct = default)
    {
        var version = await UserVersionAsync(db, ct);
        if (version >= Version) return;

        if (!await TableExistsAsync(db, "client_replicas", ct))
        {
            // Fresh store: model-driven DDL for the client tables only — a host
            // context may carry its own entities alongside AddSyncClient.
            foreach (var stmt in CreateStatements(db, tablePrefix: "client_"))
                await db.Database.ExecuteSqlRawAsync(stmt, ct);
            await SetUserVersionAsync(db, Version, ct);
            return;
        }

        if (version < 2)
        {
            // v2 (f307712 et al.): conflict rows keyed by monotonic Seq — the
            // PK change needs a table rebuild; Outcome/ServerId/
            // UncoveredScopes ride along or get ALTERed onto mid-version DBs.
            if (!await ColumnExistsAsync(db, "client_conflicts", "Seq", ct))
                await RebuildAsync(db, "client_conflicts", ct);
            await EnsureColumnAsync(db, "client_conflicts", "Outcome", ct);
            await EnsureColumnAsync(db, "client_conflicts", "ServerId", ct);
            await EnsureColumnAsync(db, "client_sync_state", "UncoveredScopes",
                ct, notNullDefault: "'[]'");
            await SetUserVersionAsync(db, 2, ct);
        }
        if (version < 3)
        {
            // v3 (009b8fc): repair-bound bookkeeping on the conflict queue.
            await EnsureColumnAsync(db, "client_conflicts", "OpSeq", ct);
            await EnsureColumnAsync(db, "client_conflicts", "Attempts",
                ct, notNullDefault: "0");
            await SetUserVersionAsync(db, 3, ct);
        }
        if (version < 4)
        {
            // v4: contract epoch (schema-evolution stamps).
            await EnsureColumnAsync(db, "client_sync_state", "ContractSeq", ct);
            await SetUserVersionAsync(db, 4, ct);
        }
    }

    /// <summary>Recreate a client table at the current model shape, copying
    /// the columns both schemas share (sqlite can't ALTER a primary key).</summary>
    private static async Task RebuildAsync(DbContext db, string table, CancellationToken ct)
    {
        var entity = db.Model.GetEntityTypes()
            .FirstOrDefault(e => e.GetTableName() == table)
            ?? throw new InvalidOperationException($"no entity mapped to '{table}'");
        var modelCols = entity.GetProperties()
            .Select(p => p.GetColumnName(StoreObjectIdentifier.Table(table, null)) ?? p.Name)
            .ToList();
        var oldCols = await ColumnsAsync(db, table, ct);
        var shared = modelCols.Where(oldCols.Contains).ToList();

        var create = CreateStatements(db)
            .Where(s => s.Contains($"\"{table}\"")).ToList();
        if (create.Count == 0)
            throw new InvalidOperationException($"no CREATE statements for '{table}'");

        var cols = string.Join(", ", shared.Select(c => $"\"{c}\""));
        await db.Database.ExecuteSqlRawAsync(
            $"ALTER TABLE \"{table}\" RENAME TO \"{table}_old\"", ct);
        try
        {
            foreach (var stmt in create)
                await db.Database.ExecuteSqlRawAsync(stmt, ct);
            if (shared.Count > 0)
                await db.Database.ExecuteSqlRawAsync(
                    $"INSERT INTO \"{table}\" ({cols}) SELECT {cols} FROM \"{table}_old\"", ct);
            await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{table}_old\"", ct);
        }
        catch
        {
            // Rebuild failed mid-way: restore the old table as the named one so
            // a retry sees the pre-migration shape (sqlite DDL isn't
            // transactional across separate ExecuteSqlRaw calls).
            var hasNew = await TableExistsAsync(db, table, ct);
            var hasOld = await TableExistsAsync(db, $"{table}_old", ct);
            if (hasNew && hasOld)
                await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{table}\"", ct);
            if (await TableExistsAsync(db, $"{table}_old", ct))
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"{table}_old\" RENAME TO \"{table}\"", ct);
            throw;
        }
    }

    /// <summary>CREATE statements for the model's tables — statements naming
    /// <paramref name="tablePrefix"/> when given (indexes reference the table,
    /// so the filter catches both CREATE TABLE and CREATE INDEX).</summary>
    private static List<string> CreateStatements(DbContext db, string? tablePrefix = null)
    {
        var script = db.Database.GenerateCreateScript();
        return script.Split(';')
            .Select(s => s.Trim())
            .Where(s => s.Length > 0
                && (tablePrefix is null || s.Contains($"\"{tablePrefix}")))
            .ToList();
    }

    private static async Task EnsureColumnAsync(DbContext db, string table,
        string column, CancellationToken ct, string? notNullDefault = null)
    {
        if (await ColumnExistsAsync(db, table, column, ct)) return;
        var entity = db.Model.GetEntityTypes()
            .First(e => e.GetTableName() == table);
        var prop = entity.GetProperties()
            .First(p => (p.GetColumnName(StoreObjectIdentifier.Table(table, null)) ?? p.Name) == column);
        var type = prop.GetColumnType() ?? "TEXT";
        var nullable = prop.IsNullable ? "" : " NOT NULL";
        var dflt = notNullDefault ?? (prop.IsNullable ? null
            : throw new InvalidOperationException(
                $"column '{table}.{column}' is NOT NULL — a default is required to ALTER it on"));
        await db.Database.ExecuteSqlRawAsync(
            $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type}{nullable}"
                + (dflt is null ? "" : $" DEFAULT {dflt}"), ct);
    }

    private static async Task<bool> TableExistsAsync(DbContext db, string table,
        CancellationToken ct)
    {
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$t";
        var p = cmd.CreateParameter(); p.ParameterName = "$t"; p.Value = table;
        cmd.Parameters.Add(p);
        if (cmd.Connection!.State != System.Data.ConnectionState.Open)
            await cmd.Connection.OpenAsync(ct);
        return (long)(await cmd.ExecuteScalarAsync(ct))! > 0;
    }

    private static async Task<bool> ColumnExistsAsync(DbContext db, string table,
        string column, CancellationToken ct) =>
        (await ColumnsAsync(db, table, ct)).Contains(column);

    private static async Task<HashSet<string>> ColumnsAsync(DbContext db, string table,
        CancellationToken ct)
    {
        var cols = new HashSet<string>();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
        if (cmd.Connection!.State != System.Data.ConnectionState.Open)
            await cmd.Connection.OpenAsync(ct);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) cols.Add(reader.GetString(1));
        return cols;
    }

    private static async Task<int> UserVersionAsync(DbContext db, CancellationToken ct)
    {
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        if (cmd.Connection!.State != System.Data.ConnectionState.Open)
            await cmd.Connection.OpenAsync(ct);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task SetUserVersionAsync(DbContext db, int version,
        CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync($"PRAGMA user_version = {version}", ct);
}
