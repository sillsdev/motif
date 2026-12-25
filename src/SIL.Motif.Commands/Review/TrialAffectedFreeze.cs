using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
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
    internal static CommandOutcome<string> ScopeOf(EnqueueTrialRequest request) => ScopeOf(request.Scope);

    internal static CommandOutcome<string> ScopeOf(string? scope) =>
        scope is null ? CommandOutcome<string>.Success(TrialUniverse.ScopeAuto)
        : TrialUniverse.Scopes.Contains(scope) ? CommandOutcome<string>.Success(scope)
        : CommandOutcome<string>.Refused(new Refusal(RefusalCodes.TrialScopeInvalid, FailureReason.InvalidArgument,
            $"--scope takes 'auto', 'affected' or 'all', not '{scope}'. Next: leave --scope out to screen only when it pays, " +
            "pass --scope affected to screen whatever it costs, or pass --scope all to parse every word."));

    /// <summary>
    /// Returns <paramref name="request"/> with the words of the Affected Set and its canary, its frozen limits and the record of both.
    /// A request that names its own words is returned as it is.
    /// </summary>
    internal static CommandOutcome<EnqueueTrialRequest> Freeze(EnqueueTrialRequest request, ProjectParseLease? admission,
        string? parserPath, CancellationToken cancellationToken, BaselineRowRepair? repair = null, Action<string>? onProgress = null)
    {
        if (request.Words is not null || request.AllWords) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        var scope = ScopeOf(request);
        if (!scope.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(scope.Refusal!);
        var corpus = AffectedRunner.SourcesOf(request.FwDataPath);
        if (!corpus.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(corpus.Refusal!);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            // SourcesOf needs no Baseline; only exempt or unreadable Proposals skip the corpus check.
            if (!corpus.Value!.Any(source => source.Kind == AffectedSet.Corpus) && NeedsATrial(database, project, request.ProposalId))
                return CommandOutcome<EnqueueTrialRequest>.Refused(NoCorpus());
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            // No Baseline to read the Texts from: the Trial measures the Default Selection and freezes no Affected Set.
            if (baseline is null || !File.Exists(baseline.FwDataPath))
                return CommandOutcome<EnqueueTrialRequest>.Success(request with { Scope = null });
            // The limits the Trial runs under, frozen once: the budget rule and the parse read the same ones.
            var limits = request.Limits ?? JobCommands.ResolveTrialLimits(database, project, null, parserPath)?.Limits;
            string intent;
            string? failure = null;
            try { intent = ProposalIntent(database, request.ProposalId); }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
            {
                // An unreadable Proposal fails closed to the whole corpus.
                (intent, failure) = (request.ProposalId, scope.Value != TrialUniverse.ScopeAll ? "intent" : null);
            }
            // A Trial waits for a parser slot; its screen budget counts only active time once a slot is held.
            using var budget = AffectedBudget.Resolve(null, new ProjectConfigurationReader().Read(project).AffectedBudgetMs, boundSlotWait: false);
            AffectedRun? run = null;
            if (scope.Value != TrialUniverse.ScopeAll && failure is null)
            {
                var computed = AffectedRunner.Compute(database, project, baseline, request.ProposalId, corpus.Value!, limits, budget,
                    parseLeaseHeld: admission is not null, requireBaselineRows: true, cancellationToken,
                    scope: scope.Value!, onProgress: onProgress);
                if (computed.Succeeded) run = computed.Value;
                else if (computed.Refusal!.Code == RefusalCodes.ParseAlreadyRunning) return CommandOutcome<EnqueueTrialRequest>.Refused(computed.Refusal);
                else failure = computed.Refusal.Code;
            }
            var (set, universe, screen, marksSent) = run is null
                ? WholeCorpus(database, baseline, corpus.Value!, failure is null ? ScopeAll : Unavailable + ":" + failure)
                : (run.Set, run.Universe, run.Screen, run.MarksSent);
            var kept = ExcludeDefaultSelection(database, project, universe, set);
            if (!kept.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(kept.Refusal!);
            var (frozenDefault, universe2, set2) = kept.Value!;
            universe = universe2;
            set = set2;
            // Words with no saved parse are measured now and saved, so the next Trial finds them.
            var asked = new HashSet<string>(StringComparer.Ordinal);
            // Saving the repair can push an older run out of retention, so a second pass parses the words it alone held.
            CommandOutcome<AssessCommandResponse>? last = null;
            for (var pass = 0; pass < 2 && run is not null && set.NoRowForms is { Count: > 0 } missing &&
                 Repair(repair) is { } parse; pass++)
            {
                asked.UnionWith(missing);
                var parsed = parse(missing, limits, baseline.Token);
                if (parsed.Refusal is { Reason: FailureReason.Cancelled } cancelled)
                    return CommandOutcome<EnqueueTrialRequest>.Refused(cancelled);
                last = parsed;
                if (!parsed.Succeeded)
                    ProjectDiagnosticLog.Append(request.FwDataPath, "Trial could not parse the words with no saved Baseline parse.",
                        new InvalidOperationException(parsed.Refusal!.Message));
                var again = ExcludeDefaultSelection(database, project, run.Universe, run.Remeasure());
                if (!again.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(again.Refusal!);
                set = again.Value!.Set;
                if (!parsed.Succeeded) break;
            }
            var repaired = asked.Except(set.NoRowForms ?? []).Count();
            var forms = set.Rows.Select(row => row.Form).ToArray();
            var affected = Record(scope.Value!, set, universe.Count, screen, marksSent) with
            {
                RepairedBaselineRows = repaired,
                UnmeasuredReason = WhyAnotherParseCannotHelp(last, asked, set.NoRowForms),
            };
            var canary = Canary(universe, set, forms, intent, baseline.Token, ReadCanarySize(project));
            var words = canary.Words.Count == 0 ? forms : [.. forms.Concat(canary.Words).Order(StringComparer.Ordinal)];
            return CommandOutcome<EnqueueTrialRequest>.Success(request with
            {
                Scope = null, Words = words, Limits = limits, FrozenSelection = frozenDefault, Affected = affected, Canary = canary.Record, CanaryWords = canary.Words,
            });
        });
    }

    /// <summary>Parses words that have no saved Baseline parse on the screened Baseline and saves the results.</summary>
    internal delegate CommandOutcome<AssessCommandResponse> BaselineRowRepair(IReadOnlyList<string> words, TrialLimits? limits,
        SIL.Motif.Contract.Baselines.BaselineToken screened);

    // Null when an Assessment of the words could still measure them.
    private static string? WhyAnotherParseCannotHelp(CommandOutcome<AssessCommandResponse>? repair,
        IReadOnlySet<string> asked, IReadOnlyCollection<string>? unmeasured)
    {
        if (repair is null || unmeasured is not { Count: > 0 }) return null;
        if (repair.Refusal is { Code: "assess.baseline-changed" })
            return "The project changed while the Trial was measuring them. Run the Trial again.";
        return repair.Succeeded && unmeasured.All(asked.Contains)
            ? "They were parsed, but no saved result matches their spelling (first: " +
              string.Join(", ", unmeasured.Order(StringComparer.Ordinal).Take(3).Select(OutputText.Nfc)) +
              "), so another parse cannot measure them. Correct those spellings in the project's Sources, then run the Trial again."
            : null;
    }

    /// <summary>Lets a test wrap the repair, to fail it or change what it is asked.</summary>
    internal static readonly TestHook<Func<BaselineRowRepair, BaselineRowRepair>> RepairOverride = new();

    private static BaselineRowRepair? Repair(BaselineRowRepair? repair) =>
        repair is not null && RepairOverride.Value is { } wrap ? wrap(repair) : repair;

    /// <summary>What the default Selection leaves of a universe and set: the frozen Selection and the words outside its excluded Texts.</summary>
    internal sealed record DefaultKept(FrozenDefaultSelection? Frozen, IReadOnlyList<UniverseWord> Universe, AffectedSetResult Set);

    internal static CommandOutcome<DefaultKept> ExcludeDefaultSelection(MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project,
        IReadOnlyList<UniverseWord> universe, AffectedSetResult set)
    {
        if (new NamedSelectionRepository(database).GetDefault() is not { ExcludedTextIds.Count: > 0 })
            return CommandOutcome<DefaultKept>.Success(new DefaultKept(null, universe, set));
        var resolved = JobCommands.ResolveFrozenDefault(database, project);
        return resolved is null
            ? CommandOutcome<DefaultKept>.Refused(JobCommands.UnresolvedExclusionRefusal(database)!)
            : CommandOutcome<DefaultKept>.Success(DropExcludedOnly(resolved.Value.Frozen, resolved.Value.Words, universe, set));
    }

    // Words only the default Selection's excluded Texts hold stay out of the set and canary.
    internal static DefaultKept DropExcludedOnly(FrozenDefaultSelection frozen, IEnumerable<string> keptWords,
        IReadOnlyList<UniverseWord> universe, AffectedSetResult set)
    {
        var kept = keptWords.Select(AffectedSet.Normalize).ToHashSet(StringComparer.Ordinal);
        var excludedOnly = universe.Where(word => word.Sources is [AffectedSet.Texts] && !kept.Contains(word.Form))
            .Select(word => word.Form).ToHashSet(StringComparer.Ordinal);
        if (excludedOnly.Count == 0) return new DefaultKept(frozen, universe, set);
        var kept2 = new DefaultKept(frozen, [.. universe.Where(word => !excludedOnly.Contains(word.Form))],
            set with { Rows = [.. set.Rows.Where(row => !excludedOnly.Contains(row.Form))] });
        if (set.NoRowForms is not { } noRow) return kept2;
        string[] stillHeld = [.. noRow.Where(form => !excludedOnly.Contains(form))];
        return kept2 with { Set = kept2.Set with { NoRowForms = stillHeld, NoRowWords = stillHeld.Length } };
    }

    // Without text no loss shows outside the declared sets, so only a Trial-exempt Proposal runs without it.
    private static bool NeedsATrial(MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project, string proposalId)
    {
        try
        {
            var proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(ReadProposal(database, proposalId)));
            return !AutonomousTrialGate.ExemptOperations(project, proposal.Operations);
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException or
            FormatException or ContractParseException or System.Text.Json.JsonException)
        {
            // A Proposal that cannot be read is refused as such by the steps that follow.
            return false;
        }
    }

    private static Refusal NoCorpus() => new(RefusalCodes.CorpusNoSource, FailureReason.InvalidArgument,
        "The project registers no text corpus, so a Trial could not see a word the change loses outside the declared word sets. " +
        "Next: register its words or texts with `motif source add <id> --name <name> --kind word-list --path <file> " +
        "--project <fwdata> --apply` (--kind corpus for a folder of texts), then run the Trial again.");

    private static ProposalRecord ReadProposal(MotifDatabase database, string proposalId)
    {
        var repository = new ProposalRepository(database);
        var id = CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId));
        var record = repository.Get(id);
        return record.DraftName is null ? repository.GetFinalized(id).Item1 : record;
    }

    private static string ProposalIntent(MotifDatabase database, string proposalId) =>
        Trials.ReadCurrentIntentDigest(ReadProposal(database, proposalId)) ?? proposalId;

    private static int ReadCanarySize(SIL.Motif.Contract.Projects.ProjectLocator project) =>
        new ProjectConfigurationReader().Read(project).TrialCanary;

    // The whole corpus: every word of the Texts and the corpus, with the reason it is.
    private static (AffectedSetResult Set, IReadOnlyList<UniverseWord> Universe, MarkedScreenRun? Screen, int MarksSent) WholeCorpus(
        MotifDatabase database, SIL.Motif.Worker.Baselines.BaselineRecord baseline, IReadOnlyList<SourceWords> corpus, string reason)
    {
        using var before = SIL.Motif.Host.Baselines.BaselineReadCache.Open(baseline.FwDataPath);
        var universe = AffectedSet.UniverseOf(LcmWordformCorpus.ExtractForms(before.Cache), corpus);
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
        {
            BudgetWords = set.StoppedWords + set.MarginWords,
            NoBaselineRow = set.NoRowWords,
            ScreenDetail = screen?.FailureDetail is { Length: > 0 } detail ? detail : null,
            ScreenCost = screen?.Cost,
            WholeCorpusOperationId = set.WholeCorpusOperationId,
            WholeCorpusDetail = set.WholeCorpusDetail,
        };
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
        return new CanaryDraw(new TrialCanary(words.Length, seed, AffectedSet.Digest(words)) { Requested = Math.Max(0, size) }, words);
    }

    internal static long Seed(string intentDigest, SIL.Motif.Contract.Baselines.BaselineToken baseline) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(intentDigest + "\n" + baseline.SemanticSnapshotDigest)), 0);

    internal static string Rank(long seed, string form) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + form)));
}
