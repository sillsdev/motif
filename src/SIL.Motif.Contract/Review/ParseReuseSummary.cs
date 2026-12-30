using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>Reused versus parsed word counts for one side of a Trial, plus the reason if reuse was refused.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SideReuseCounts(
    [property: JsonRequired, JsonPropertyName("reusedWords")] int ReusedWords,
    [property: JsonRequired, JsonPropertyName("parsedWords")] int ParsedWords)
{
    /// <summary>Why stored parses were refused and words were parsed again; absent when reuse was not refused.</summary>
    [JsonPropertyName("reuseRefusedReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReuseRefusedReason { get; init; }
}

/// <summary>Reused versus parsed word counts recorded for the Before and After sides of a Trial.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParseReuseSummary(
    [property: JsonPropertyName("before"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SideReuseCounts? Before = null,
    [property: JsonPropertyName("after"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SideReuseCounts? After = null);
