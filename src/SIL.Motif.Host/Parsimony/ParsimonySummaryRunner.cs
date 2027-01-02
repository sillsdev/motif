using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Projects;
using SIL.Motif.Projection.HumanJudgments;

namespace SIL.Motif.Host.Parsimony;

/// <summary>Facts already produced by an earlier <c>grammar-health</c> call over the same project state.</summary>
/// <param name="Facts">The validated facts artifact whose lease the caller still holds.</param>
/// <param name="ReadInPart">Whether the parser reported reading only part of the project.</param>
public sealed record PrefetchedParsimonyFacts(PanGlossFactsArtifact Facts, bool ReadInPart);

/// <summary>What one summary reads: a saved project, the rulings its owner holds, and the limits to warn at.</summary>
/// <param name="FwDataPath">The project file the parser reads; nothing is written beside it.</param>
/// <param name="BaselineToken">The token of the state that file holds.</param>
/// <param name="Judgments">The rulings, read where the caller already has the project open.</param>
/// <param name="Limits">The project's own limits, replacing the starting ones by measure id.</param>
/// <param name="Automatic">Whether nobody asked: an automatic run does not check a very large grammar.</param>
/// <param name="Known">Finding ids already seen, by measure id; each check then names the findings not among them first.</param>
/// <param name="OnFacts">
/// Reads the facts file, given its path and model fingerprint, while the run holds it. An automatic run over a very
/// large grammar still writes the facts for this caller, and checks nothing.
/// </param>
/// <param name="ParserPath">The PanGloss executable used for cache keying when <paramref name="Cache"/> is set.</param>
/// <param name="Cache">Optional bounded cache of summaries keyed on exact source, parser, version, and ruling inputs.</param>
/// <param name="PrefetchedFacts">Optional facts already written by a fused <c>grammar-health</c> call; skips launching PanGloss.</param>
public sealed record ParsimonySummaryRequest(string FwDataPath, BaselineToken BaselineToken,
    HumanJudgmentLineageProjection Judgments,
    IReadOnlyDictionary<string, ParsimonyWarningLimit>? Limits = null, bool Automatic = false,
    IReadOnlyDictionary<string, IReadOnlySet<string>>? Known = null, Action<string, string>? OnFacts = null,
    string? ParserPath = null, ParsimonySummaryCache? Cache = null,
    PrefetchedParsimonyFacts? PrefetchedFacts = null);

/// <summary>One finding's identity, kept so a later run can tell which findings are new.</summary>
public sealed record ParsimonySummaryFinding(string FindingId, string EvidenceDigest);

/// <summary>One finding as a summary names it.</summary>
public sealed record ParsimonySummaryItem(string FindingId, string EvidenceDigest, string Name, string State);

/// <summary>
/// One check's answer. <paramref name="Count"/> is null when the check could not say, so that never reads as zero;
/// an inconclusive count is a lower bound, and <paramref name="OverLimit"/> is null when it cannot settle the limit.
/// </summary>
public sealed record ParsimonyCheckSummary(string MeasureId, ParsimonyMeasureStatus Status, long? Count,
    long? Checked, long Limit, bool? OverLimit, long Suppressed, IReadOnlyList<ParsimonySummaryItem> First,
    string? Detail, string Unit, string Tier, IReadOnlyList<ParsimonySummaryFinding> Findings,
    long AgentSuppressed = 0);

/// <summary>
/// Every check's answer, or why nothing was checked, and the rulings that conflict or could not be read, so were
/// not applied.
/// </summary>
public sealed record ParsimonySummary(string? NotCheckedReason, IReadOnlyList<ParsimonyCheckSummary> Checks,
    IReadOnlyList<ParsimonyUnresolvedJudgmentViewRow> UnresolvedRulings);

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
        // A capture releases the Baseline it replaces, so a published one is held while it is read.
        using var baselineLease = AssessmentRunLock.AcquireForBaseline(request.FwDataPath, cancellationToken);
        var unresolved = ParsimonyDispositionQuery.Project("facts-only", null, request.BaselineToken.BundleDigest,
            [], request.Judgments).Unresolved;
        var tooLarge = request.Automatic &&
            FwDataGrammarCountsReader.CountEntries(request.FwDataPath) is var entries && entries > AutomaticEntryLimit
            ? new ParsimonySummaryResult(new ParsimonySummary(
                $"not checked: {entries} entries is above the {AutomaticEntryLimit} an automatic run checks.", [],
                unresolved), null)
            : null;
        if (tooLarge is not null && request.OnFacts is null) return tooLarge;

        var cacheKey = request.Cache?.TryKey(request);
        if (request.PrefetchedFacts is null && request.OnFacts is null && cacheKey is not null &&
            request.Cache!.TryGet(cacheKey) is { } cached)
            return new ParsimonySummaryResult(cached, null);

        PanGlossFactsArtifact? facts;
        bool readInPart;
        IDisposable? lease = null;
        if (request.PrefetchedFacts is { } prefetched)
        {
            facts = prefetched.Facts;
            readInPart = prefetched.ReadInPart;
        }
        else
        {
            var outcome = await invoker.RunAsync(
                new PanGlossRequest.GrammarHealth(request.FwDataPath, Path.GetFileNameWithoutExtension(request.FwDataPath),
                    StoredAnalysisComparison.Off)
                {
                    FactsContextJson = ParsimonyFactsContext.ForBaseline(request.BaselineToken), FactsLight = true,
                }, "parsimony-grammar-facts", cancellationToken).ConfigureAwait(false);
            if (outcome is not PanGlossOutcome.Completed completed)
                return new ParsimonySummaryResult(null, outcome);
            lease = completed.FactsArtifactLease;
            readInPart = completed.ReadInPart;
            facts = completed.Facts;
            if (!readInPart && facts is null)
            {
                lease?.Dispose();
                return new ParsimonySummaryResult(null, outcome);
            }
        }
        using var holdLease = lease;
        if (!readInPart && facts is { } written)
            request.OnFacts?.Invoke(written.Path, written.ModelFingerprint);
        if (tooLarge is not null)
        {
            if (cacheKey is not null) request.Cache!.Put(cacheKey, tooLarge.Summary!);
            return tooLarge;
        }
        if (readInPart)
            return new ParsimonySummaryResult(new ParsimonySummary(null, ParsimonyWarningLimits.Defaults.Select(pair =>
                new ParsimonyCheckSummary(pair.Key, ParsimonyMeasureStatus.NotAvailable, null, null,
                    (request.Limits?.GetValueOrDefault(pair.Key) ?? pair.Value).For(null), null, 0, [],
                    "The parser read only part of the project: it could not read its writing systems.",
                    "", Tier(pair.Key), [])).ToArray(),
                unresolved), null);

        // The digests a ruling matches fold in these two versions, so they stay what a stored Report used.
        var digests = new MeasureDigestContext(facts!.SchemaVersion, EvidenceSchema.Version,
            ParsimonyEvidenceScopeKind.ProjectApproved, null, null);
        using var session = ParsimonyQuerySession.OpenFactsOnly(facts.Path, request.BaselineToken, digests,
            cancellationToken);
        var checks = new List<ParsimonyCheckSummary>();
        foreach (var (measureId, starting) in ParsimonyWarningLimits.Defaults)
        {
            var limit = request.Limits?.GetValueOrDefault(measureId) ?? starting;
            checks.Add(Summarize(session, measureId, limit, request.Judgments,
                request.Known?.GetValueOrDefault(measureId), cancellationToken));
        }
        var summary = new ParsimonySummary(null, checks.AsReadOnly(), unresolved);
        if (cacheKey is not null) request.Cache!.Put(cacheKey, summary);
        return new ParsimonySummaryResult(summary, null);
    }

    private static ParsimonyCheckSummary Summarize(ParsimonyQuerySession session, string measureId,
        ParsimonyWarningLimit limit, HumanJudgmentLineageProjection judgments, IReadOnlySet<string>? known,
        CancellationToken cancellation)
    {
        var result = MeasureRunner.Execute(measureId, session, session.BundleId, cancellation);
        var rulings = ParsimonyDispositionQuery.Project(session.BundleId, null, session.BaselineToken.BundleDigest,
            result.Findings, judgments);
        var families = result.FamilyDescriptions ?? new Dictionary<string, string>(StringComparer.Ordinal);
        return Answer(measureId, result, rulings, limit,
            finding => ParsimonyReportProducer.Caption(session, finding, families), known);
    }

    /// <summary>One check's answer: its findings with the ruled ones taken out, counted in the check's own unit.</summary>
    internal static ParsimonyCheckSummary Answer(string measureId, ParsimonyMeasureResult result,
        ParsimonyDispositionProjection rulings, ParsimonyWarningLimit limit, Func<ParsimonyFinding, string> name,
        IReadOnlySet<string>? known = null)
    {
        var run = result.Run;
        // A finding a conflicting ruling names says so rather than passing for an unruled one.
        var states = rulings.Findings.ToDictionary(row => row.Finding.FindingId,
            row => row.JudgmentState == "unresolved" ? "unresolved" : row.State, StringComparer.Ordinal);
        var unruled = result.Findings.Where(finding =>
            states[finding.FindingId] is not ("suppressed" or "agent-suppressed")).ToArray();
        var status = run.Status;
        var detail = run.Detail;
        long? count = null;
        long suppressed = 0;
        long agentSuppressed = 0;
        if (run.Number is { } number)
        {
            var all = Counted(measureId, result, result.Findings);
            if (all != number.Numerator)
            {
                status = ParsimonyMeasureStatus.NotAvailable;
                detail = $"The check counted {number.Numerator} {number.Unit} but its findings hold {all}, " +
                    "so its count cannot be trusted.";
            }
            else
            {
                var personSuppressed = result.Findings.Where(finding => states[finding.FindingId] == "suppressed").ToArray();
                var withPerson = unruled.Concat(personSuppressed).ToArray();
                count = Counted(measureId, result, unruled);
                var countedWithPerson = Counted(measureId, result, withPerson);
                suppressed = countedWithPerson - count.Value;
                agentSuppressed = all - countedWithPerson;
                // A check that could not finish found at least this many, so finding none says nothing.
                if (count == 0 && status != ParsimonyMeasureStatus.Computed) count = null;
            }
        }
        var allowed = limit.For(run.EligibleItems);
        bool? over = count is not { } found ? null
            : found > allowed ? true
            : status == ParsimonyMeasureStatus.Computed ? false : null;
        // The measure's own order ranks its findings; the ruling projection lists them by id.
        var ranked = known is null ? unruled.AsEnumerable()
            : unruled.OrderBy(finding => known.Contains(finding.FindingId));
        var first = ranked.Take(NamedItems).Select(finding => new ParsimonySummaryItem(finding.FindingId,
            finding.EvidenceDigest, name(finding), states[finding.FindingId])).ToArray();
        return new ParsimonyCheckSummary(measureId, status, count, run.EligibleItems, allowed, over, suppressed,
            first, detail, run.Unit, Tier(measureId), result.Findings.Select(finding =>
                new ParsimonySummaryFinding(finding.FindingId, finding.EvidenceDigest)).ToArray(),
            agentSuppressed);
    }

    private static string Tier(string measureId) => MeasureCatalog.Find(measureId)!.Tier.ToString();

    // What a set of findings amounts to in the unit of the check's own number.
    private static long Counted(string measureId, ParsimonyMeasureResult result,
        IReadOnlyList<ParsimonyFinding> findings) => measureId switch
    {
        // One finding for each group, numbered with its redundant copies.
        "P-allo-duplicate-form" or "P-entry-duplicate" or "P-env-duplicate" or "P-lexeme-near-duplicate" or
            "P-variant-same-shape" => findings.Sum(finding => finding.Number.Numerator),
        // Entries, and one entry can belong to several families.
        "P-allo-alternation-family" => findings.SelectMany(finding => result.FamilyEntries![finding.GroupKey!])
            .Distinct(StringComparer.Ordinal).Count(),
        _ => findings.Count,
    };
}
