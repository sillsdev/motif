using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Computes a Trial's Affected Set and canary and freezes them into its request, so that the Trial measures exactly those words.
/// A set that cannot be computed soundly is the whole corpus, with the reason; the Trial never parses fewer words than it says.
/// </summary>
internal static class TrialAffectedFreeze
{
    /// <summary>The reason a <c>--scope all</c> Trial states for parsing the whole corpus.</summary>
    internal const string ScopeAll = "scope:all";

    /// <summary>The reason prefix when the set could not be computed: the whole corpus, then the code of what stopped it.</summary>
    internal const string Unavailable = "affected-unavailable";

    /// <summary>The scope a request asks for, or the refusal when it names none of <see cref="TrialUniverse.Scopes"/>.</summary>
    internal static CommandOutcome<string> ScopeOf(EnqueueTrialRequest request) =>
        request.Scope is null || request.Scope == TrialUniverse.Scopes[0]
            ? CommandOutcome<string>.Success(TrialUniverse.Scopes[0])
            : request.Scope == TrialUniverse.Scopes[1]
            ? CommandOutcome<string>.Success(TrialUniverse.Scopes[1])
            : CommandOutcome<string>.Refused(new Refusal(RefusalCodes.TrialScopeInvalid, FailureReason.InvalidArgument,
                $"--scope takes 'affected' or 'all', not '{request.Scope}'. Next: leave --scope out for the Affected Set, or pass --scope all."));

    /// <summary>
    /// Returns <paramref name="request"/> with the words of the Affected Set and its canary, its frozen limits and the record of both.
    /// A request that names its own words is returned as it is.
    /// </summary>
    internal static CommandOutcome<EnqueueTrialRequest> Freeze(EnqueueTrialRequest request, ProjectParseLease? admission,
        string? parserPath, CancellationToken cancellationToken)
    {
        if (request.Words is not null || request.AllWords) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        var scope = ScopeOf(request);
        if (!scope.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(scope.Refusal!);
        var corpus = AffectedRunner.CorpusOf(request.FwDataPath);
        if (!corpus.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(corpus.Refusal!);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            // No Baseline to read the Texts from: the Trial captures one and parses the whole default scope, and says so.
            if (baseline is null || !File.Exists(baseline.FwDataPath))
                return CommandOutcome<EnqueueTrialRequest>.Success(request with
                {
                    Scope = null,
                    Affected = new TrialAffected(scope.Value!, TrialUniverse.WholeCorpus, 0, 0, AffectedSet.Digest([]),
                        Unavailable + ":no-baseline", [], new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("none needed", 0)),
                });
            // The limits the Trial runs under, frozen once: the budget rule and the parse read the same ones.
            var limits = request.Limits ?? JobCommands.ResolveTrialLimits(database, project, null, parserPath)?.Limits;
            string intent;
            try { intent = ProposalIntent(database, request.ProposalId); }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
            {
                // An absent or unreadable Proposal is refused by the enqueue that follows, with its own code.
                return CommandOutcome<EnqueueTrialRequest>.Success(request with { Scope = null });
            }
            AffectedRun? run = null;
            string? failure = null;
            if (scope.Value == TrialUniverse.Scopes[0])
            {
                var computed = AffectedRunner.Compute(database, project, baseline, request.ProposalId, corpus.Value!, limits,
                    parseLeaseHeld: admission is not null, requireBaselineRows: true, cancellationToken);
                if (computed.Succeeded) run = computed.Value;
                else if (computed.Refusal!.Code == RefusalCodes.ParseAlreadyRunning) return CommandOutcome<EnqueueTrialRequest>.Refused(computed.Refusal);
                else failure = computed.Refusal.Code;
            }
            var (set, universe, screen, marksSent) = run is null
                ? WholeCorpus(database, baseline, corpus.Value!, failure is null ? ScopeAll : Unavailable + ":" + failure)
                : (run.Set, run.Universe, run.Screen, run.MarksSent);
            var forms = set.Rows.Select(row => row.Form).ToArray();
            var affected = Record(scope.Value!, set, universe.Count, screen, marksSent);
            var canary = Canary(universe, set, forms, intent, baseline.Token, ReadCanarySize(project));
            var words = canary.Words.Count == 0 ? forms : [.. forms.Concat(canary.Words).Order(StringComparer.Ordinal)];
            return CommandOutcome<EnqueueTrialRequest>.Success(request with
            {
                Scope = null, Words = words, Limits = limits, Affected = affected, Canary = canary.Record, CanaryWords = canary.Words,
            });
        });
    }

    private static string ProposalIntent(MotifDatabase database, string proposalId)
    {
        var repository = new ProposalRepository(database);
        var record = repository.Get(CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId)));
        if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId)));
        return Trials.ReadCurrentIntentDigest(record) ?? proposalId;
    }

    private static int ReadCanarySize(SIL.Motif.Contract.Projects.ProjectLocator project) =>
        new ProjectConfigurationReader().Read(project).TrialCanary;

    // The whole corpus: every word of the Texts and the corpus, with the reason it is.
    private static (AffectedSetResult Set, IReadOnlyList<UniverseWord> Universe, MarkedScreenRun? Screen, int MarksSent) WholeCorpus(
        MotifDatabase database, SIL.Motif.Worker.Baselines.BaselineRecord baseline, IReadOnlyList<string> corpus, string reason)
    {
        using var before = SIL.Motif.Host.Baselines.BaselineReadCache.Open(baseline.FwDataPath);
        var universe = AffectedSet.Universe(LcmWordformCorpus.ExtractForms(before.Cache), corpus);
        return (AffectedSet.Compute(universe, AffectedMarks.None, null, null, null, reason), universe, null, 0);
    }

    private static TrialAffected Record(string scope, AffectedSetResult set, int universeWords, MarkedScreenRun? screen, int marksSent)
    {
        var whole = set.WholeCorpusReason is not null;
        var refused = screen?.Fallbacks.Count ?? 0;
        return new TrialAffected(scope, whole ? TrialUniverse.WholeCorpus : TrialUniverse.Affected, set.Rows.Count, universeWords,
            AffectedSet.Digest(set.Rows.Select(row => row.Form)), set.WholeCorpusReason,
            [.. (screen?.Fallbacks ?? []).Select(item => new TrialAffectedFallback(item.Query, item.Side, item.Code))],
            new TrialAffectedMarks(marksSent, Math.Max(0, marksSent - refused), refused),
            new TrialAffectedScreen(screen?.Backend ?? "none needed", Math.Round(screen?.Seconds ?? 0, 3)))
        { BudgetWords = set.StoppedWords + set.MarginWords, NoBaselineRow = set.NoRowWords };
    }

    /// <summary>The canary: the words of the universe outside the set, drawn by seed, and what a Trial records of them.</summary>
    internal sealed record CanaryDraw(TrialCanary Record, IReadOnlyList<string> Words);

    /// <summary>
    /// Draws up to <paramref name="size"/> words from the universe outside the set. The seed is the Proposal's revision and the Baseline,
    /// and a word's rank is the hash of the seed and the word, so one Proposal on one Baseline always draws the same words.
    /// </summary>
    internal static CanaryDraw Canary(IReadOnlyList<UniverseWord> universe, AffectedSetResult set, IReadOnlyList<string> inSet,
        string intentDigest, SIL.Motif.Contract.Baselines.BaselineToken baseline, int size)
    {
        var seed = Seed(intentDigest, baseline);
        var inside = inSet.ToHashSet(StringComparer.Ordinal);
        var words = size <= 0 ? [] : universe.Select(word => word.Form).Where(form => !inside.Contains(form))
            .OrderBy(form => Rank(seed, form), StringComparer.Ordinal).Take(size).Order(StringComparer.Ordinal).ToArray();
        return new CanaryDraw(new TrialCanary(words.Length, seed, AffectedSet.Digest(words)), words);
    }

    internal static long Seed(string intentDigest, SIL.Motif.Contract.Baselines.BaselineToken baseline) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(intentDigest + "\n" + baseline.SemanticSnapshotDigest)), 0);

    private static string Rank(long seed, string form) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + form)));
}
