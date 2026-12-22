using System;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The Motif and PanGloss builds that made a Trial. A Trial's verdict holds only for the build that produced it, so Apply
/// compares this with the build it runs on.
/// </summary>
/// <param name="MotifSourceSha">The full Git SHA of the Motif source, or null for a build with no source revision (a local Debug build).</param>
/// <param name="MotifVersion">The Motif product version.</param>
/// <param name="PanglossVersion">The PanGloss version the Trial's parser reported, or null when it could not be read.</param>
public sealed record TrialBuild(
    [property: JsonPropertyName("motifSourceSha"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MotifSourceSha,
    [property: JsonPropertyName("motifVersion")] string MotifVersion,
    [property: JsonPropertyName("panglossVersion"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PanglossVersion)
{
    /// <summary>
    /// The identity of the compiled Motif assemblies, recorded only when there is no source SHA to compare, so that two
    /// unstamped builds of different source never pass for one another.
    /// </summary>
    [JsonPropertyName("unstampedBuildId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnstampedBuildId { get; init; }

    /// <summary>
    /// Whether this build's Motif engine is <paramref name="running"/>'s: the same source SHA, or for builds with none the
    /// same compiled assemblies.
    /// </summary>
    public bool IsSameMotifAs(TrialBuild running)
    {
        ArgumentNullException.ThrowIfNull(running);
        return running.MotifSourceSha is { } sha
            ? string.Equals(MotifSourceSha, sha, StringComparison.OrdinalIgnoreCase)
            : MotifSourceSha is null && UnstampedBuildId is { } id && id == running.UnstampedBuildId;
    }

    /// <summary>The build as one line for a refusal or a text report.</summary>
    public string Describe() =>
        $"Motif {MotifVersion} (source {MotifSourceSha ?? "unknown, build " + (UnstampedBuildId ?? "unrecorded")}), " +
        $"PanGloss {PanglossVersion ?? "unknown"}";
}
