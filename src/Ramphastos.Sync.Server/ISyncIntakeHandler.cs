using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Ramphastos.Patch;
using Ramphastos.Sync.EfCore;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>
/// One pushed op handed to the app for validation. <see cref="EffectiveDiff"/>
/// is what will be journaled on accept — the client's diff on a clean base,
/// still the client's diff after a disjoint merge (it applies onto current).
/// The app stages domain mutations on <see cref="Db"/> without saving — the
/// pipeline owns SaveChanges so the group stays atomic.
/// </summary>
public sealed record SyncIntakeRequest(
    string Tenant, string User, string Device, PushOp Op,
    IReadOnlyList<PatchOp> EffectiveDiff,
    JsonNode? Base, JsonNode? Current,
    DbContext Db, ISyncOpCapture Capture);

/// <summary>Validation outcome for a pushed op.</summary>
public abstract record IntakeVerdict
{
    private IntakeVerdict() { }

    /// <summary>Op accepted; <paramref name="EffectiveDiff"/> overrides the
    /// journaled diff when the app canonicalizes ops. <paramref name="Scope"/>
    /// tags the journaled row — REQUIRED for aggregates the journal has never
    /// seen: an untagged create broadcasts tenant-wide to every replica.</summary>
    public sealed record Accept(IReadOnlyList<PatchOp>? EffectiveDiff = null,
        string? Scope = null) : IntakeVerdict;

    /// <summary>Op rejected — recorded as a conflict with
    /// <paramref name="Reason"/>; aborts the op's group.</summary>
    public sealed record Reject(string Reason) : IntakeVerdict;
}

/// <summary>
/// The app-owned intake boundary — rights → rules → references → version.
/// The library owns transport, ordering, idempotency, and the ledger; this
/// handler owns validation and stages the domain effect. Called inside the
/// intake unit of work: stage entity changes on <see cref="SyncIntakeRequest.Db"/>
/// WITHOUT calling SaveChanges; post semantic ops via <see cref="SyncIntakeRequest.Capture"/>.
/// <para>Wire-derived identity beats doc-derived: when staging entities, pin
/// the entity key to the aggregate in <c>Op.Agg</c> and the tenant to
/// <c>request.Tenant</c> — never trust ids or tenant fields carried inside
/// the pushed diff's document. A mapper that mints an id on empty desyncs
/// the entity from the journal key, and a doc-carried tenant lets a push
/// write into a foreign tenant.</para>
/// </summary>
public interface ISyncIntakeHandler
{
    Task<IntakeVerdict> HandleAsync(SyncIntakeRequest request, CancellationToken ct);
}
