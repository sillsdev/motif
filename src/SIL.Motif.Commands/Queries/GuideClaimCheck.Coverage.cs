using System.Globalization;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The per-section roll-up of <c>guide check --claims</c> (ADR 0005): each Guide section's claims summed into fits, fits unverified, does not fit and
/// unknown with types and tokens, a status and its judgement calls recorded or staged, and the words no section's words block covers. It adds no evaluator of its own: the roll-up reads the
/// claim runs, and the remainder is one corpus query that excludes every words block.
/// </summary>
public static partial class GuideClaimCheck
{
    /// <summary>
    /// One entry per record of <paramref name="records"/> in Guide order (a record with no claim is <see cref="GdrSectionStatus.Unclaimed"/>), rolled
    /// up over the claims in <paramref name="sources"/> whose runs are in <paramref name="runs"/> (same order). A claim whose record is not in
    /// <paramref name="records"/> adds an entry at the end rather than being dropped. <paramref name="decisions"/> gives each section number the judgement calls
    /// the Baseline records and how many more an open Draft stages; a section it omits has none.
    /// </summary>
    public static IReadOnlyList<GdrSectionCoverage> Sections(IReadOnlyList<(string Gdr, string Title)> records, IReadOnlyList<GdrClaimSource> sources,
        IReadOnlyList<GdrClaimRun> runs, IReadOnlyList<GdrSyncFinding> findings, IReadOnlyDictionary<string, (int Recorded, int Staged)>? decisions = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(findings);
        if (sources.Count != runs.Count) throw new ArgumentException("Every claim source has exactly one run.", nameof(runs));
        var keys = records.ToList();
        foreach (var gdr in sources.Select(source => source.Gdr).Distinct(StringComparer.Ordinal))
            if (!keys.Any(record => record.Gdr == gdr)) keys.Add((gdr, gdr));
        var byGdr = new Dictionary<string, List<GdrClaimRun>>(StringComparer.Ordinal);
        foreach (var run in runs) (byGdr.TryGetValue(run.Gdr ?? "", out var list) ? list : byGdr[run.Gdr ?? ""] = []).Add(run);
        var found = findings.Where(finding => finding.Gdr is not null).GroupBy(finding => finding.Gdr!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return [.. keys.Select(record =>
        {
            var mine = byGdr.GetValueOrDefault(record.Gdr) ?? [];
            var ran = mine.Where(run => run.Status == GdrQueryBlockStatus.Ok).ToArray();
            var findingCount = found.GetValueOrDefault(record.Gdr);
            var status = findingCount > 0 ? GdrSectionStatus.Stale : mine.Count == 0 ? GdrSectionStatus.Unclaimed
                : ran.Length < mine.Count ? GdrSectionStatus.NotRun : GdrSectionStatus.Current;
            var (recorded, staged) = decisions?.GetValueOrDefault(record.Gdr) ?? default;
            return new GdrSectionCoverage(record.Gdr, record.Title, mine.Count, ran.Length, mine.Count - ran.Length,
                ran.Sum(run => run.Words ?? 0), ran.Sum(run => run.Tokens ?? 0), ran.Sum(run => run.Fits), ran.Sum(run => run.FitsUnverified),
                ran.Sum(run => run.DoesNotFit), ran.Sum(run => run.UnknownPredicted), ran.Sum(run => run.Unknown), findingCount, status, recorded, staged,
                staged > 0 ? GdrSectionDecision.Staged : recorded > 0 ? GdrSectionDecision.Recorded : GdrSectionDecision.None);
        })];
    }

    /// <summary>
    /// The attested words no claim's words block returns, from the corpus those blocks read: one query for the corpus's totals and one whose
    /// <c>where</c> is <c>not (...)</c> of every words block that ran, each with <c>Limit</c> 1, so no word is held. When the check cannot be made
    /// (no claim ran, the claims read more than one corpus, a refusal, a cold parse index) the answer says why and counts nothing.
    /// </summary>
    public static GdrGuideRemainder Remainder(IReadOnlyList<GdrClaimSource> sources, IReadOnlyList<GdrClaimRun> runs, string projectPath, TimeSpan timeout,
        Actor actor, string? parserPath, bool buildIndex, string? atGrammar) => Remainder(sources, runs, projectPath, timeout, actor, parserPath, buildIndex, atGrammar, null);

    internal static GdrGuideRemainder Remainder(IReadOnlyList<GdrClaimSource> sources, IReadOnlyList<GdrClaimRun> runs, string projectPath, TimeSpan timeout,
        Actor actor, string? parserPath, bool buildIndex, string? atGrammar, Seams? seams)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(projectPath);
        ArgumentNullException.ThrowIfNull(actor);
        if (sources.Count != runs.Count) throw new ArgumentException("Every claim source has exactly one run.", nameof(runs));
        var ran = sources.Where((_, index) => runs[index].Status == GdrQueryBlockStatus.Ok).ToArray();
        var notCounted = sources.Count - ran.Length;
        GdrGuideRemainder Not(string why) => new(null, null, null, null, 0, notCounted, null, why);
        if (sources.Count == 0) return Not("the Guide has no motif-claim block");
        if (ran.Length == 0) return Not("no claim ran, so no words block was counted; see the claim lines");
        var requests = new List<CorpusFormsRequest>();
        var wheres = new List<string>();
        var baseDirectory = GuideEvidenceRunner.BaseDirectoryOf(projectPath);
        foreach (var source in ran)
        {
            if (source.Words is not { } words || !QueryRunLine.TryParseRun(words.Run, out var line, out _) || line.Corpus is not { GroupBy: null, Where.Length: > 0 } corpus ||
                !CorpusRunLine.TryResolve(corpus, baseDirectory, projectPath, out var request, out _))
                return Not($"the words block of claim {source.Claim.Id} could not be read again");
            if (atGrammar is not null)
                request = request with { At = "file:" + atGrammar, ProjectPath = string.IsNullOrWhiteSpace(request.ProjectPath) ? request.ProjectPath : atGrammar };
            requests.Add(request with { Limit = 1, Sum = "tokens", Approved = null, ApprovedAnalyses = null });
            wheres.Add(corpus.Where!);
        }
        var shapes = requests.Select(request => (request.CorpusPath, request.FoldCase, request.ProjectPath, request.GrammarPath, request.At)).Distinct().Count();
        if (shapes > 1) return Not($"the claims' words blocks read {shapes.ToString(CultureInfo.InvariantCulture)} different corpora, so one remainder is not defined; give them one corpus");
        var universe = Run(requests[0] with { Where = null }, timeout, actor, parserPath, buildIndex, seams, "the corpus", out var universeFailure);
        if (universe is null) return Not(universeFailure!.Code is { } c ? c + ": " + universeFailure.Message : universeFailure.Message);
        var left = Run(requests[0] with { Where = string.Join(" and ", wheres.Distinct(StringComparer.Ordinal).Select(where => $"not ({where})")) }, timeout, actor, parserPath,
            buildIndex, seams, "the words no claim covers", out var leftFailure);
        if (left is null) return Not(leftFailure!.Code is { } code ? code + ": " + leftFailure.Message : leftFailure.Message);
        var complete = ParseComplete(left) && universe.ReadingsInfo?.Complete != false;
        return new GdrGuideRemainder(universe.Totals?.Types ?? universe.Matched, universe.Totals?.Tokens ?? 0, left.Totals?.Types ?? left.Matched, left.Totals?.Tokens ?? 0,
            ran.Length, notCounted, complete, null);
    }
}
