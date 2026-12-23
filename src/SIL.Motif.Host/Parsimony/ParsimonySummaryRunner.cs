using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Projects;
using SIL.Motif.Projection.HumanJudgments;

namespace SIL.Motif.Host.Parsimony;

/// <summary>What one summary reads: a saved project, the rulings its owner holds, and the limits to warn at.</summary>
/// <param name="FwDataPath">The project file the parser reads; nothing is written beside it.</param>
/// <param name="BaselineToken">The token of the state that file holds.</param>
/// <param name="Judgments">The rulings, read where the caller already has the project open.</param>
/// <param name="Limits">The project's own limits, replacing the starting ones by measure id.</param>
/// <param name="Automatic">Whether nobody asked: an automatic run does not check a very large grammar.</param>
public sealed record ParsimonySummaryRequest(string FwDataPath, BaselineToken BaselineToken,
    HumanJudgmentLineageProjection Judgments,
    IReadOnlyDictionary<string, ParsimonyWarningLimit>? Limits = null, bool Automatic = false);

/// <summary>One finding as a summary names it.</summary>
public sealed record ParsimonySummaryItem(string FindingId, string EvidenceDigest, string Name, string State);

/// <summary>
/// One check's answer. <paramref name="Count"/> is null when the check could not say, so that never reads as zero;
/// an inconclusive count is a lower bound, and <paramref name="OverLimit"/> is null when it cannot settle the limit.
/// </summary>
public sealed record ParsimonyCheckSummary(string MeasureId, ParsimonyMeasureStatus Status, long? Count,
    long? Checked, long Limit, bool? OverLimit, long Suppressed, IReadOnlyList<ParsimonySummaryItem> First,
    string? Detail);

/// <summary>Every check's answer, or why nothing was checked.</summary>
public sealed record ParsimonySummary(string? NotCheckedReason, IReadOnlyList<ParsimonyCheckSummary> Checks);

/// <summary>A summary, or the parser outcome that stopped it.</summary>
public sealed record ParsimonySummaryResult(ParsimonySummary? Summary, PanGlossOutcome? Failure);

/// <summary>Runs the summary's checks in process over grammar facts read from the project file, with no evidence file.</summary>
public static class ParsimonySummaryRunner
{
    /// <summary>The most entries an automatic run checks.</summary>
    public const int AutomaticEntryLimit = 10_000;

    /// <summary>How many items each check names.</summary>
    public const int NamedItems = 10;

    /// <summary>Reads the facts, runs every check with the rulings applied and returns one short answer for each.</summary>
    public static async Task<ParsimonySummaryResult> RunAsync(IPanGlossInvoker invoker, ParsimonySummaryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Automatic && FwDataGrammarCountsReader.CountEntries(request.FwDataPath) is var entries &&
            entries > AutomaticEntryLimit)
            return new ParsimonySummaryResult(new ParsimonySummary(
                $"not checked: {entries} entries is above the {AutomaticEntryLimit} an automatic run checks.", []), null);

        var outcome = await invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(request.FwDataPath, Path.GetFileNameWithoutExtension(request.FwDataPath),
                StoredAnalysisComparison.Off)
            {
                FactsContextJson = ParsimonyFactsContext.ForBaseline(request.BaselineToken), FactsLight = true,
            }, "parsimony-grammar-facts", cancellationToken).ConfigureAwait(false);
        if (outcome is not PanGlossOutcome.Completed { Facts: { } facts } completed)
            return new ParsimonySummaryResult(null, outcome);
        using var lease = completed.FactsArtifactLease;

        // The digests a ruling matches fold in these two versions, so they stay what a stored Report used.
        var digests = new MeasureDigestContext(facts.SchemaVersion, EvidenceSchema.Version,
            ParsimonyEvidenceScopeKind.ProjectApproved, null, null);
        using var session = ParsimonyQuerySession.OpenFactsOnly(facts.Path, request.BaselineToken, digests,
            cancellationToken);
        var checks = new List<ParsimonyCheckSummary>();
        foreach (var (measureId, starting) in ParsimonyWarningLimits.Defaults)
        {
            var limit = request.Limits?.GetValueOrDefault(measureId) ?? starting;
            checks.Add(Summarize(session, measureId, limit, request.Judgments, cancellationToken));
        }
        return new ParsimonySummaryResult(new ParsimonySummary(null, checks.AsReadOnly()), null);
    }

    private static ParsimonyCheckSummary Summarize(ParsimonyQuerySession session, string measureId,
        ParsimonyWarningLimit limit, HumanJudgmentLineageProjection judgments, CancellationToken cancellation)
    {
        var result = MeasureRunner.Execute(measureId, session, session.BundleId, cancellation);
        var run = result.Run;
        var rulings = ParsimonyDispositionQuery.Project(session.BundleId, null, session.BaselineToken.BundleDigest,
            result.Findings, judgments);
        var suppressed = rulings.Findings.Where(row => row.State == "suppressed")
            .Sum(row => Weight(measureId, row.Finding));
        long? count = run.Number is null ? null : Math.Max(0, run.Number.Numerator - suppressed);
        // A check that could not finish found at least this many, so finding none says nothing.
        if (count == 0 && run.Status != ParsimonyMeasureStatus.Computed) count = null;
        var allowed = limit.For(run.EligibleItems);
        bool? over = count is not { } found ? null
            : found > allowed ? true
            : run.Status == ParsimonyMeasureStatus.Computed ? false : null;
        var families = result.FamilyDescriptions ?? new Dictionary<string, string>(StringComparer.Ordinal);
        // The measure's own order ranks its findings; the ruling projection lists them by id.
        var states = rulings.Findings.ToDictionary(row => row.Finding.FindingId, row => row.State, StringComparer.Ordinal);
        var first = result.Findings.Where(finding => states[finding.FindingId] != "suppressed").Take(NamedItems)
            .Select(finding => new ParsimonySummaryItem(finding.FindingId, finding.EvidenceDigest,
                ParsimonyReportProducer.Caption(session, finding, families), states[finding.FindingId]))
            .ToArray();
        return new ParsimonyCheckSummary(measureId, run.Status, count, run.EligibleItems, allowed, over, suppressed,
            first, run.Detail);
    }

    // What one finding adds to its check's count: the redundant copies of a duplicate group, otherwise one.
    private static long Weight(string measureId, ParsimonyFinding finding) => measureId is
        "P-allo-duplicate-form" or "P-allo-repeated-form" or "P-entry-duplicate" or "P-env-duplicate" or
        "P-lexeme-near-duplicate" or "P-variant-same-shape" or "P-allo-alternation-family"
            ? finding.Number.Numerator : 1;
}
