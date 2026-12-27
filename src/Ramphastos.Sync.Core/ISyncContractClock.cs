namespace Ramphastos.Sync.Core;

/// <summary>
/// Host-provided contract epoch: the manifest aggregate's current journal
/// seq per tenant. Journal rows get stamped with it (<see cref="IContractStamp"/>);
/// a host without contract management returns null and every stamp stays
/// null — epochs are opt-in, never mandatory.
/// </summary>
public interface ISyncContractClock
{
    /// <summary>Current contract seq for the tenant — stamped onto every
    /// journaled row at write time.</summary>
    Task<long?> CurrentSeqAsync(string tenant, CancellationToken ct = default);
}
