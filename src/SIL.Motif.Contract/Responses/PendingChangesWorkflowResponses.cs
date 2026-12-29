using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The outcome of applying the current pending changes, and the success document of
/// <c>apply --all-pending --json</c>.</summary>
/// <remarks>
/// Nothing pending is a success, not a refusal: it returns a summary and no <see cref="Receipt"/>.
/// <see cref="Applied"/> is true exactly when a receipt is present; inconsistent documents throw.
/// </remarks>
public sealed record ApplyPendingResult
{
    [JsonConstructor]
    private ApplyPendingResult(bool applied, ApplyProjection? receipt, string summary)
    {
        if (applied != receipt is not null)
            throw new ArgumentException("A pending Apply has a Receipt exactly when it applied something.",
                nameof(receipt));
        if (string.IsNullOrWhiteSpace(summary))
            throw new ArgumentException("A pending Apply requires a display summary.", nameof(summary));
        Applied = applied;
        Receipt = receipt;
        Summary = summary;
    }

    /// <summary>The result when there were no pending changes, so nothing was applied.</summary>
    public static ApplyPendingResult NothingPending { get; } = new(false, null, "Nothing to apply.");

    /// <summary>The result of an Apply that ran, recorded <paramref name="receipt"/>, and summarized its changes.</summary>
    public static ApplyPendingResult AppliedWith(ApplyProjection receipt, string summary) =>
        new(true, receipt ?? throw new ArgumentNullException(nameof(receipt)), summary);

    /// <summary>Always true, so a reader can tell this document from a failure envelope.</summary>
    [JsonPropertyOrder(0)] public bool Ok => true;

    /// <summary>Whether Motif applied a Proposal.</summary>
    [JsonPropertyOrder(1)] public bool Applied { get; }

    /// <summary>The recorded Receipt; null when nothing was pending.</summary>
    [JsonPropertyOrder(2)] public ApplyProjection? Receipt { get; }

    /// <summary>Short text a person can use to understand the pending changes that were applied.</summary>
    [JsonPropertyOrder(3)] public string Summary { get; }

    /// <summary>Schema-additive sub-stage timings and LibLCM load count for this Apply call.</summary>
    [JsonPropertyOrder(4), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApplyTimings? Timings { get; init; }
}

/// <summary>Sub-stage wall timings and LibLCM load count emitted by <c>apply --json</c>.</summary>
/// <param name="TotalSeconds">Wall seconds for the Apply call.</param>
/// <param name="ProjectLoads">Number of LibLCM XML project loads performed during the call.</param>
/// <param name="Stages">Elapsed seconds per sub-stage (e.g., <c>lock-wait</c>, <c>liblcm-load</c>, <c>dry-run</c>, <c>apply-ops</c>, <c>xml-save</c>, <c>receipt-write</c>); nested stages such as <c>liblcm-load</c> and <c>file-copy</c> may overlap enclosing stages.</param>
public sealed record ApplyTimings(
    [property: JsonPropertyName("totalSeconds")] double TotalSeconds,
    [property: JsonPropertyName("projectLoads")] int ProjectLoads,
    [property: JsonPropertyName("stages")] IReadOnlyDictionary<string, double> Stages);
