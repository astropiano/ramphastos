using System.Text.Json.Nodes;
using Ramphastos.Sync.Core;

namespace Ramphastos.Sync.EfCore;

/// <summary>
/// Domain-owned mapping entity → synced DTO. Register one per entity type the
/// journal covers; the interceptor calls it inside SaveChanges, in-transaction.
/// </summary>
public interface ISyncProjection
{
    Type EntityType { get; }
    /// <summary>Aggregate identity for the journal, e.g. "wo/{id}".</summary>
    AggregateKey AggregateOf(object entity);
    /// <summary>Entity → synced DTO as JsonNode (id-keyed child collections).</summary>
    JsonNode Project(object entity);
}

/// <summary>Delegate-based projection registration.</summary>
public sealed class SyncProjection<TEntity> : ISyncProjection
{
    private readonly Func<TEntity, AggregateKey> _aggregate;
    private readonly Func<TEntity, JsonNode> _project;

    public SyncProjection(Func<TEntity, AggregateKey> aggregate, Func<TEntity, JsonNode> project)
    {
        _aggregate = aggregate;
        _project = project;
    }

    public SyncProjection(Func<TEntity, string> aggregate, Func<TEntity, JsonNode> project)
        : this(e => new AggregateKey(aggregate(e)), project)
    {
    }

    public Type EntityType => typeof(TEntity);
    public AggregateKey AggregateOf(object entity) => _aggregate((TEntity)entity);
    public JsonNode Project(object entity) => _project((TEntity)entity);
}
