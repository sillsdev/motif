using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Serializes any projection record to JSON, with Motif's camel-case, null-omission and wire-enum conventions:
/// the other renderer over the same object that the CLI's text renderer turns into text (ADR 0018 decision 1).
/// Structured emission is part of a report's definition of done, not a later flag, so every projection uses
/// this rather than a bespoke writer per surface.
/// </summary>
public static class ProjectionJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ShownMorphs.OmitPlain } },
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Names not ordinals, domain converters first so JobStatus stays "queued" rather than "Queued".
        Converters =
        {
            new NfcStringJsonConverter(),
            new SIL.Motif.Contract.Jobs.JobStatusJsonConverter(),
            new SIL.Motif.Contract.Jobs.JobFailureCategoryJsonConverter(),
            new JsonStringEnumConverter(),
        },
    };

    private static readonly JsonSerializerOptions LineOptions = new(Options) { WriteIndented = false };

    public static string Serialize<T>(T projection) => JsonSerializer.Serialize(projection, Options);

    /// <summary>Serializes a projection on one line, for a JSONL row.</summary>
    public static string SerializeLine<T>(T projection) => JsonSerializer.Serialize(projection, LineOptions);

    /// <summary>Serializes a projection as UTF-8 with the same wire conventions as the text form.</summary>
    public static byte[] ToUtf8Bytes<T>(T projection) => JsonSerializer.SerializeToUtf8Bytes(projection, Options);

    /// <summary>The same projection as a JSON tree, for a caller that adds fields to it before it is rendered.</summary>
    public static System.Text.Json.Nodes.JsonNode? ToNode<T>(T projection) =>
        JsonSerializer.SerializeToNode(projection, Options);

    /// <summary>Reads a response back with the same conventions it was written with.</summary>
    /// <remarks>
    /// A consumer that reconstructs the options itself has to know the naming policy and that reasons are
    /// written as names — two facts nothing was telling it. Reading through here makes the round trip one
    /// module's business rather than every caller's.
    /// </remarks>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
