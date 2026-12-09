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

        return app;
    }
}
