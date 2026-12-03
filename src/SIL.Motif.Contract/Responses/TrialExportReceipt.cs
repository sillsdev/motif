using SIL.Motif.Contract.Assess;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>The bounded receipt returned by either surface for a retained Trial export.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialExportReceipt(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] string Path,
    [property: JsonRequired] long Bytes,
    [property: JsonRequired] string Sha256,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReportId,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReportDigest,
    [property: JsonRequired] TrialExportDenominators Denominators,
    [property: JsonRequired] string ProposalRevision,
    [property: JsonRequired] string BaselineBundle,
    [property: JsonRequired] long PublishMilliseconds,
    [property: JsonRequired] bool ComparisonComplete,
    [property: JsonRequired] bool PathIsStoreSuffix)
{
    /// <summary>The requested words, present only when the caller gives a cursor or a limit.</summary>
    public TrialExportPage? Page { get; init; }

    /// <summary>The per-word parser work limit the Trial ran under; absent for a Trial that froze none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParserWorkLimit? PerWordParserWorkLimit { get; init; }

    /// <summary>What the automatic second pass did; present only when the Trial ran one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialExportSecondPass? SecondPass { get; init; }
}

/// <summary>
/// The automatic second pass of a Trial: every word the first pass left unfinished on a side was measured once more on
/// that side under a raised parser work limit (10 times the first pass's unless the project sets one). A word that
/// finished in the first pass on a side is not parsed again there. A word still unfinished afterwards keeps its reason in the export.
/// </summary>
/// <param name="Words">Expanded forms measured again on at least one side.</param>
/// <param name="Settled">Of those, forms now measured to the end on both sides.</param>
/// <param name="StillUnmeasured">Of those, forms still unfinished on a side.</param>
/// <param name="WorkLimit">The parser work limit the second pass ran under; null when the pass was skipped.</param>
/// <param name="Seconds">The time the Trial's own second-pass parsing took, on both sides together.</param>
/// <param name="Forms">Every form measured again, whole and uncapped, with the parser work it needed on each side.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialExportSecondPass(
    [property: JsonRequired] int Words,
    [property: JsonRequired] int Settled,
    [property: JsonRequired] int StillUnmeasured,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] ParserWorkLimit? WorkLimit,
    [property: JsonRequired] double Seconds,
    [property: JsonRequired] IReadOnlyList<TrialExportSecondPassForm> Forms)
{
    /// <summary>Why a second-pass run gave nothing, per side, when one was attempted and failed; its words stay unfinished.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Failed { get; init; }

    /// <summary>Why no second pass ran (<c>explicit-limits</c>: the caller supplied the Trial's limits); null when it was not skipped.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Skipped { get; init; }

    /// <summary>The note a Trial carries when the caller's own limits left no second-pass limit to run under.</summary>
    public static TrialExportSecondPass NotRun(string reason) => new(0, 0, 0, null, 0, []) { Skipped = reason };
}

/// <summary>
/// One form of the second pass. A side's <c>Reparsed</c> flag tells a side that finished in the first pass (false, work
/// null) from a side that ran again (true); a null work value on a re-parsed side means the parser reported none.
/// <paramref name="Unfinished"/> is null when the form is settled, else the reason on each side still unfinished.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialExportSecondPassForm(
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string Form,
    [property: JsonRequired] bool BeforeReparsed,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? BeforeWork,
    [property: JsonRequired] bool AfterReparsed,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? AfterWork,
    [property: JsonRequired] bool Settled,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Unfinished);

/// <summary>A page in the retained export's frozen word order.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialExportPage(
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NextCursor,
    [property: JsonRequired] IReadOnlyList<JsonElement> Words)
{
    /// <summary>The word rows in a page when the caller gives no limit, and the spacing of the stored page offsets.</summary>
    public const int Size = 100;
}

/// <summary>Counts over frozen Trial cases, their expanded forms, and completed candidate searches.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialExportDenominators(
    [property: JsonRequired] int Submitted,
    [property: JsonRequired] int Expanded,
    [property: JsonRequired] int Finished,
    [property: JsonRequired] TrialExportSideCounts Before,
    [property: JsonRequired] TrialExportSideCounts After);

/// <summary>Expanded-form counts for one side of the Trial; on the before side, Dispatched also counts forms reused from retained Baseline Assessments.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialExportSideCounts([property: JsonRequired] int Dispatched, [property: JsonRequired] int Finished);
