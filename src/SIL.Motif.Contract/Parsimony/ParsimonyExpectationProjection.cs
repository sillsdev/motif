using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Parsimony;

/// <summary>The frozen positive and negative input shape consumed by Parsimony measures and paired verification.</summary>
/// <param name="Contract">The versioned shape identifier.</param>
/// <param name="ProjectId">The FieldWorks project whose saved input was projected.</param>
/// <param name="Digest">A digest of the complete normalized expectation input.</param>
/// <param name="ReviewedNegatives">Human-confirmed surface and reading cases from the Notebook.</param>
/// <param name="ApprovedReadings">Native default-human Approved readings, projected separately.</param>
/// <param name="DisapprovedReadings">Native default-human Disapproved readings, projected separately.</param>
/// <param name="Issues">Conflicting and unavailable input that must not enter unqualified rates.</param>
public sealed record ParsimonyExpectationProjection(
    string Contract,
    string ProjectId,
    string Digest,
    IReadOnlyList<ReviewedNegativeExpectation> ReviewedNegatives,
    IReadOnlyList<NativeReadingExpectation> ApprovedReadings,
    IReadOnlyList<NativeReadingExpectation> DisapprovedReadings,
    IReadOnlyList<ParsimonyExpectationIssue> Issues)
{
    /// <summary>The exact input contract for restrictiveness measures and paired verification.</summary>
    public const string ContractVersion = "parsimony-expectations/v1";

    /// <summary>How many rows each list holds when the lists are one page of the projection; null when the answer is whole.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ParsimonyExpectationTotals? Totals { get; init; }

    /// <summary>The cursor that starts the next page, which runs through the reviewed negatives, the approved and disapproved readings and then the issues; null at the end or when this is not a page.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding every row, when <c>out</c> asked for one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>How many rows the projection holds in all four lists.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int RowTotal => Totals?.Sum ?? ReviewedNegatives.Count + ApprovedReadings.Count + DisapprovedReadings.Count + Issues.Count;

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public ParsimonyExpectationProjection WithNextStep(Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page of the four lists read as one run of rows; the digest and the totals still describe all of them.</summary>
    public ParsimonyExpectationProjection Window(int offset, int limit)
    {
        var negatives = ResultPaging.Slice(offset, limit, 0, ReviewedNegatives.Count);
        var approved = ResultPaging.Slice(offset, limit, ReviewedNegatives.Count, ApprovedReadings.Count);
        var disapproved = ResultPaging.Slice(offset, limit, ReviewedNegatives.Count + ApprovedReadings.Count, DisapprovedReadings.Count);
        var issues = ResultPaging.Slice(offset, limit, ReviewedNegatives.Count + ApprovedReadings.Count + DisapprovedReadings.Count, Issues.Count);
        var totals = new ParsimonyExpectationTotals(ReviewedNegatives.Count, ApprovedReadings.Count, DisapprovedReadings.Count, Issues.Count);
        return this with
        {
            ReviewedNegatives = [.. ReviewedNegatives.Skip(negatives.Start).Take(negatives.Take)],
            ApprovedReadings = [.. ApprovedReadings.Skip(approved.Start).Take(approved.Take)],
            DisapprovedReadings = [.. DisapprovedReadings.Skip(disapproved.Start).Take(disapproved.Take)],
            Issues = [.. Issues.Skip(issues.Start).Take(issues.Take)],
            Totals = totals,
            NextCursor = ResultPaging.NextCursor(offset, negatives.Take + approved.Take + disapproved.Take + issues.Take, totals.Sum),
        };
    }
}

/// <summary>How many rows each list of a Parsimony expectation projection holds, when the answer is one page of it.</summary>
public sealed record ParsimonyExpectationTotals(int ReviewedNegatives, int ApprovedReadings, int DisapprovedReadings, int Issues)
{
    /// <summary>The rows in all four lists.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Sum => ReviewedNegatives + ApprovedReadings + DisapprovedReadings + Issues;
}

/// <summary>One effective Notebook negative, retaining exact case and revision provenance.</summary>
public sealed record ReviewedNegativeExpectation(
    string CaseId,
    string JudgmentId,
    string RevisionId,
    string NotebookRecordId,
    string ContentDigest,
    string WritingSystem,
    string Form,
    string Context,
    NegativeJudgmentTarget Target,
    string? WordformId,
    string? AnalysisId,
    string? Reason,
    JudgmentActor Actor,
    DateTimeOffset? JudgedAtUtc,
    JudgmentSource? Source,
    string Status,
    string? Issue);

/// <summary>One deduplicated native Opinion signature for a surface and writing system.</summary>
/// <param name="Opinion">The authoritative default-human Opinion stored by FieldWorks.</param>
/// <param name="WritingSystem">The exact writing-system tag for the surface form.</param>
/// <param name="Form">The surface form normalized to NFD.</param>
/// <param name="Morphs">The ordered Form/MSA/InflType identity, with nulls preserved as unavailable data.</param>
/// <param name="SourceWordformIds">Every source wordform identity represented by this signature.</param>
/// <param name="SourceAnalysisIds">Every source analysis identity represented by this signature.</param>
/// <param name="UnavailableReason">Why the morphology cannot support an exact parser comparison, if applicable.</param>
public sealed record NativeReadingExpectation(
    string Opinion,
    string WritingSystem,
    string Form,
    IReadOnlyList<ParseMorph> Morphs,
    IReadOnlyList<string> SourceWordformIds,
    IReadOnlyList<string> SourceAnalysisIds,
    string? UnavailableReason);

/// <summary>A visible conflict or unavailable source that remains outside expectation denominators.</summary>
public sealed record ParsimonyExpectationIssue(string SourceKind, string SourceId, string Code, string Detail);
