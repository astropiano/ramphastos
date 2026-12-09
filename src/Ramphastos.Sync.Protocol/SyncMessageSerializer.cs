using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Ramphastos.Sync.Protocol;

/// <summary>
/// Reads and writes durable-sync envelopes. Type dispatch is on the "type"
/// field; unknown majors are rejected on deserialize.
/// </summary>
public static class SyncMessageSerializer
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    public static JsonObject Serialize(SyncMessage message) =>
        JsonSerializer.SerializeToNode(message, message.GetType(), Options)!.AsObject();

    public static SyncMessage Deserialize(JsonObject envelope)
    {
        var type = envelope["type"]?.GetValue<string>()
            ?? throw new JsonException("Missing 'type' on message envelope.");

        SyncMessage message = type switch
        {
            SyncMessageType.Pull => envelope.Deserialize<SyncPullMessage>(Options)!,
            SyncMessageType.Page => envelope.Deserialize<SyncPageMessage>(Options)!,
            SyncMessageType.Push => envelope.Deserialize<SyncPushMessage>(Options)!,
            SyncMessageType.Result => envelope.Deserialize<SyncResultMessage>(Options)!,
            _ => throw new JsonException($"Unknown sync message type '{type}'."),
        };

        if (message.V != SyncProtocolConstants.Version)
            throw new JsonException($"Unsupported sync protocol version {message.V}.");

        return message;
    }
}
