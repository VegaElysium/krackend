namespace Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon;

using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using global::Pigeon.Messaging;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Encodes a retained response independently of the duplicate delivery's routing metadata.
/// </summary>
internal sealed record PigeonOrchestrationResponseSnapshot(
    JsonNode Payload,
    OrchestrationExecutionResultMetadata Result)
{
    public const string ResponseMetadataKey = "Krackend.Orchestration.Response.v1";
    public const string CompletionMetadataKey = "SquirrelBox.Inbox.Completion.Metadata.v1";

    /// <summary>Captures the response using the same serializer as the Pigeon producer.</summary>
    public static string Capture(object payload, OrchestrationExecutionResultMetadata result, ISerializer serializer)
        => new JsonObject
        {
            ["schemaVersion"] = 1,
            ["payload"] = payload is null ? null : JsonNode.Parse(serializer.Serialize(payload)),
            ["result"] = JsonSerializer.SerializeToNode(result)
        }.ToJsonString();

    /// <summary>Reads only the known response format and never resolves arbitrary CLR type names.</summary>
    public static bool TryRead(IReadOnlyDictionary<string, string> metadata, out PigeonOrchestrationResponseSnapshot snapshot)
    {
        snapshot = null;
        if (metadata is null || !metadata.TryGetValue(CompletionMetadataKey, out var completion))
            return false;

        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(completion);
            if (saved is null || !saved.TryGetValue(ResponseMetadataKey, out var response))
                return false;
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out var version) || !version.TryGetInt32(out var number) || number != 1
                || !root.TryGetProperty("payload", out var payload)
                || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty(nameof(OrchestrationExecutionResultMetadata.Succeeded), out var succeeded)
                || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            var resultMetadata = result.Deserialize<OrchestrationExecutionResultMetadata>();
            if (resultMetadata?.Metadata is null)
                return false;
            snapshot = new(JsonNode.Parse(payload.GetRawText()), resultMetadata);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}
