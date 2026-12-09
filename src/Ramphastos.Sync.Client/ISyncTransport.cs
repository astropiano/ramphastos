using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Ramphastos.Sync.Protocol;

namespace Ramphastos.Sync.Client;

/// <summary>How the client reaches the authority — HTTP, loopback, or IPC.</summary>
public interface ISyncTransport
{
    Task<SyncPageMessage> PullAsync(SyncPullMessage pull, CancellationToken ct = default);
    Task<SyncResultMessage> PushAsync(SyncPushMessage push, CancellationToken ct = default);
}

/// <summary>Stateless HTTP transport against <c>/sync/pull|push</c>.</summary>
public sealed class HttpSyncTransport(HttpClient http, string baseUrl) : ISyncTransport
{
    private readonly string _base = baseUrl.TrimEnd('/');

    public async Task<SyncPageMessage> PullAsync(SyncPullMessage pull, CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync($"{_base}/sync/pull", pull,
            SyncMessageSerializer.Options, ct);
        response.EnsureSuccessStatusCode();
        var envelope = await response.Content.ReadFromJsonAsync<JsonObject>(
            SyncMessageSerializer.Options, ct);
        return (SyncPageMessage)SyncMessageSerializer.Deserialize(envelope!);
    }

    public async Task<SyncResultMessage> PushAsync(SyncPushMessage push, CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync($"{_base}/sync/push", push,
            SyncMessageSerializer.Options, ct);
        response.EnsureSuccessStatusCode();
        var envelope = await response.Content.ReadFromJsonAsync<JsonObject>(
            SyncMessageSerializer.Options, ct);
        return (SyncResultMessage)SyncMessageSerializer.Deserialize(envelope!);
    }
}
