using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Server;

/// <summary>
/// Stateless sync endpoints: pull/push/profile plus offset-addressed blob
/// chunks. Authentication and tenant resolution belong to the host — endpoints
/// read identity from the scoped <see cref="ISyncIdentity"/>.
/// </summary>
public static class SyncEndpoints
{
    public static IEndpointRouteBuilder MapSyncEndpoints(this IEndpointRouteBuilder app,
        string prefix = "/sync")
    {
        var g = app.MapGroup(prefix);

        g.MapPost("/pull", async (SyncPullMessage pull, SyncPullEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.PullAsync(pull, ct)));

        g.MapPost("/push", async (SyncPushMessage push, SyncIntakePipeline pipeline, CancellationToken ct) =>
            Results.Ok(await pipeline.PushAsync(push, ct)));

        g.MapGet("/profile", async (ISyncIdentity id, ISyncProfileProvider profiles, CancellationToken ct) =>
        {
            var p = await profiles.ResolveAsync(id, 0, ct);
            return Results.Ok(new { version = p.Version, scopes = p.Scopes });
        });

        // Resumable blobs: PUT appends at the blob's current length only;
        // GET .../length is the resume handshake.
        g.MapPut("/blobs/{id}", async (string id, [FromQuery] long offset, HttpRequest req,
            SyncJournalStore store, ISyncIdentity identity, CancellationToken ct) =>
        {
            var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ct);
            var chunk = ms.ToArray();
            try
            {
                var length = await store.AppendBlobAsync(identity.Tenant, id, offset, chunk, ct);
                await store.Db.SaveChangesAsync(ct);
                return Results.Ok(new { id, length });
            }
            catch (InvalidOperationException e)
            {
                return Results.Conflict(new { error = e.Message });
            }
        });

        g.MapGet("/blobs/{id}/length", async (string id, SyncJournalStore store,
            ISyncIdentity identity, CancellationToken ct) =>
            await store.GetBlobAsync(identity.Tenant, id, ct) is { } blob
                ? Results.Ok(new { id, length = blob.Data.LongLength })
                : Results.NotFound());

        g.MapGet("/blobs/{id}", async (string id, SyncJournalStore store,
            ISyncIdentity identity, CancellationToken ct) =>
            await store.GetBlobAsync(identity.Tenant, id, ct) is { } blob
                ? Results.Bytes(blob.Data, "application/octet-stream")
                : Results.NotFound());

        g.MapPost("/compact/{aggregate}", async (string aggregate, SyncCompactor compactor,
            ISyncIdentity identity, CancellationToken ct) =>
            await compactor.CompactAsync(identity.Tenant, aggregate, ct) is { } seq
                ? Results.Ok(new { aggregate, seq })
                : Results.NotFound());

        // HITL conflict lifecycle (DS5): inbox, three-pane view, claim/release/resolve.
        g.MapGet("/conflicts", async ([FromQuery] string? state,
            [FromQuery] string? aggregate, [FromQuery] string? assignee,
            SyncConflictService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(state, aggregate, assignee, ct)));

        g.MapGet("/conflicts/{id:guid}", async (Guid id, SyncConflictService svc,
            CancellationToken ct) => await Conflict(svc, () => svc.GetAsync(id, ct)));

        g.MapPost("/conflicts/{id:guid}/claim", async (Guid id, SyncConflictService svc,
            CancellationToken ct) => await Conflict(svc, () => svc.ClaimAsync(id, ct)));

        g.MapPost("/conflicts/{id:guid}/release", async (Guid id, SyncConflictService svc,
            CancellationToken ct) => await Conflict(svc, () => svc.ReleaseAsync(id, ct)));

        g.MapPost("/conflicts/{id:guid}/resolve", async (Guid id,
            ResolveRequest body, SyncConflictService svc, CancellationToken ct) =>
            await Conflict(svc, () => svc.ResolveAsync(id, body.Mode,
                body.MergedDiff, body.Reason, ct)));

        return app;
    }

    /// <summary>Resolve payload: mode (theirs|ours|merge), mergedDiff for merge,
    /// mandatory reason.</summary>
    public sealed record ResolveRequest(string Mode,
        IReadOnlyList<Ramphastos.Patch.PatchOp>? MergedDiff, string? Reason);

    private static async Task<IResult> Conflict<T>(SyncConflictService _,
        Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (SyncConflictException e)
        {
            return e.Code switch
            {
                "not-found" => Results.NotFound(new { error = e.Message }),
                "bad-request" => Results.BadRequest(new { error = e.Message }),
                "forbidden" => Results.Json(new { error = e.Message }, statusCode: 403),
                _ => Results.Conflict(new { error = e.Message }),
            };
        }
    }
}
