using System.Text.Json;
using System.Text.Json.Nodes;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Execution cleanup metadata carried beside the job's existing public progress.</summary>
internal static class JobCleanupProgress
{
    private const string StatusProgress = "StatusProgress";
    private const string CleanupUnconfirmed = "TerminalCleanupUnconfirmed";
    // Retired from writes; still accepted on read so pre-change schema-97 rows remain valid.
    private const string LegacyCleanupDeadline = "TerminalCleanupDeadline";

    internal static bool Unconfirmed(string? progress) =>
        Envelope(progress)?[CleanupUnconfirmed]?.GetValue<bool>() == true;

    internal static string? PublicProgress(string? progress) =>
        Envelope(progress) is { } envelope ? envelope[StatusProgress]?.ToJsonString() : progress;

    internal static string WithUnconfirmedCleanup(string? progress)
    {
        var envelope = Wrap(progress);
        envelope[CleanupUnconfirmed] = true;
        return envelope.ToJsonString();
    }

    private static JsonObject Wrap(string? progress) =>
        Envelope(progress) ?? new JsonObject { [StatusProgress] = JsonNode.Parse(progress ?? "null") };

    private static JsonObject? Envelope(string? progress)
    {
        if (progress is null) return null;
        try
        {
            using var document = JsonDocument.Parse(progress);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (!root.TryGetProperty(CleanupUnconfirmed, out _) &&
                 !root.TryGetProperty(LegacyCleanupDeadline, out _)))
                return null;

            var envelope = new JsonObject();
            var hasLegacyDeadline = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == LegacyCleanupDeadline)
                {
                    if (hasLegacyDeadline || property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out _))
                        throw new InvalidDataException("Stored job cleanup progress has an invalid field.");
                    hasLegacyDeadline = true;
                    continue;
                }
                if (envelope.ContainsKey(property.Name) || !IsCleanupField(property))
                    throw new InvalidDataException("Stored job cleanup progress has an invalid field.");
                envelope.Add(property.Name, JsonNode.Parse(property.Value.GetRawText()));
            }
            if (!envelope.ContainsKey(StatusProgress))
                throw new InvalidDataException("Stored job cleanup progress is missing its public progress field.");
            return envelope;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Stored job progress JSON is malformed.", exception);
        }
    }

    private static bool IsCleanupField(JsonProperty property) => property.Name switch
    {
        StatusProgress => property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Null,
        CleanupUnconfirmed => property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false,
    };
}
