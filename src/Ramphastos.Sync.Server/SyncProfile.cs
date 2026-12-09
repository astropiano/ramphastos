using Ramphastos.Sync.Core;

namespace Ramphastos.Sync.Server;

/// <summary>Who is syncing — resolved per request by the host (headers, JWT, …).</summary>
public interface ISyncIdentity
{
    string Tenant { get; }
    string User { get; }
}

/// <summary>Simple identity for tests and header-free hosts.</summary>
public sealed record SyncIdentity(string Tenant, string User) : ISyncIdentity;

/// <summary>
/// A resolved sync profile: the scopes this replica may see plus the
/// rights-aware merge whitelist. Evaluated at delivery time — a scope revoked
/// mid-disconnect shrinks the next page.
/// </summary>
public sealed record SyncProfile(
    int Version, IReadOnlySet<string> Scopes, FieldWhitelist Whitelist)
{
    public static SyncProfile Open { get; } = new(1, new HashSet<string>(), FieldWhitelist.All);
    public bool Sees(string? scope) => scope is null || Scopes.Contains(scope);

    /// <summary>Optional host write gate over scope tags. When unset,
    /// <see cref="MayWrite"/> falls back to <see cref="Sees"/> — a replica may
    /// write exactly the scopes it can read. Hosts narrow it (read-only
    /// scopes); fachliche rights beyond that stay with the intake handler.
    /// </summary>
    public Func<string, bool>? WriteGuard { get; init; }

    /// <summary>May this profile push to an aggregate tagged
    /// <paramref name="scope"/>? Unscoped aggregates (null) are writable by
    /// every profile — their rows broadcast to all replicas by definition.
    /// </summary>
    public bool MayWrite(string? scope) =>
        scope is null || (WriteGuard?.Invoke(scope) ?? Sees(scope));
}

/// <summary>Host-implemented: maps identity → current sync profile.</summary>
public interface ISyncProfileProvider
{
    /// <param name="identity">The resolved sync identity.</param>
    /// <param name="clientVersion">The profile version the client last saw —
    /// informational; always return the current profile.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<SyncProfile> ResolveAsync(ISyncIdentity identity, int clientVersion, CancellationToken ct);
}
