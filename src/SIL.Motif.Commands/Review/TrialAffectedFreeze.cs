using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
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

    /// <summary>The scope a request asks for, or the refusal when it names none of <see cref="TrialUniverse.Scopes"/> or pairs <c>--audit-affected-set</c> with a non-<c>all</c> scope.</summary>
    internal static CommandOutcome<string> ScopeOf(EnqueueTrialRequest request)
    {
        var scope = ScopeOf(request.Scope);
        if (!scope.Succeeded) return scope;
        if (request.AuditAffectedSet && scope.Value != TrialUniverse.ScopeAll)
            return CommandOutcome<string>.Refused(new Refusal(RefusalCodes.TrialScopeInvalid, FailureReason.InvalidArgument,
                "--audit-affected-set requires --scope all, because it checks the Affected Set against a whole-corpus Trial."));
        return scope;
    }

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
        MaxWordsLimit? requestedMaxWords = null;
        if (request.MaxWords is not null)
        {
            try { requestedMaxWords = MaxWordsLimit.Parse(request.MaxWords); }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return CommandOutcome<EnqueueTrialRequest>.Refused(new Refusal(
                    RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                    $"--max-words must be a positive whole number or 'all', not '{request.MaxWords}'."));
            }
        }
        parserPath ??= SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate();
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
            var resolved = request.Limits is null ? JobCommands.ResolveTrialLimits(database, project, null, parserPath) : null;
            var limits = request.Limits ?? resolved?.Limits;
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
            AffectedRun? auditRun = null;
            string? auditFailure = null;
            if (scope.Value != TrialUniverse.ScopeAll && failure is null)
            {
                var computed = AffectedRunner.Compute(database, project, baseline, request.ProposalId, corpus.Value!, limits, budget,
                    parseLeaseHeld: admission is not null, requireBaselineRows: true, cancellationToken,
                    scope: scope.Value!, onProgress: onProgress);
                if (computed.Succeeded) run = computed.Value;
                else if (computed.Refusal!.Code == RefusalCodes.ParseAlreadyRunning) return CommandOutcome<EnqueueTrialRequest>.Refused(computed.Refusal);
                else failure = computed.Refusal.Code;
            }
            else if (request.AuditAffectedSet && failure is null)
            {
                var audited = AffectedRunner.Compute(database, project, baseline, request.ProposalId, corpus.Value!, limits, budget,
                    parseLeaseHeld: admission is not null, requireBaselineRows: true, cancellationToken,
                    scope: TrialUniverse.ScopeAffected, onProgress: onProgress);
                if (audited.Succeeded) auditRun = audited.Value;
                else if (audited.Refusal!.Code == RefusalCodes.ParseAlreadyRunning) return CommandOutcome<EnqueueTrialRequest>.Refused(audited.Refusal);
                else auditFailure = audited.Refusal.Code;
            }
            var (set, universe, screen, marksSent) = run is null
                ? WholeCorpus(database, baseline, corpus.Value!, failure is null ? ScopeAll : Unavailable + ":" + failure)
                : (run.Set, run.Universe, run.Screen, run.MarksSent);
            var kept = ExcludeDefaultSelection(database, project, universe, set);
            if (!kept.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(kept.Refusal!);
            var (frozenDefault, universe2, set2) = kept.Value!;
            universe = universe2;
            set = set2;
            var projectConfig = new ProjectConfigurationReader().Read(project);
            // Preserve existing unlimited behavior unless --max-words or [parser] max-words is explicitly set.
            var effectiveMaxWords = requestedMaxWords ?? projectConfig.MaxWords ?? MaxWordsLimit.All;
            // Repair missing Baseline rows only for unlimited Trials so --max-words stays bounded.
            var asked = new HashSet<string>(StringComparer.Ordinal);
            // Saving the repair can push an older run out of retention, so a second pass parses the words it alone held.
            CommandOutcome<AssessCommandResponse>? last = null;
            for (var pass = 0; effectiveMaxWords.IsAll && pass < 2 && run is not null && set.NoRowForms is { Count: > 0 } missing &&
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
            TrialAffectedAudit? audit = null;
            IReadOnlyList<string>? auditSetWords = null;
            if (request.AuditAffectedSet)
            {
                AffectedSetResult? auditSet = null;
                var auditUniverseCount = universe.Count;
                if (auditRun is not null)
                {
                    var auditKept = ExcludeDefaultSelection(database, project, auditRun.Universe, auditRun.Set);
                    if (!auditKept.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(auditKept.Refusal!);
                    auditSet = auditKept.Value!.Set;
                    auditUniverseCount = auditKept.Value.Universe.Count;
                }
                (audit, auditSetWords) = BuildAudit(auditRun, auditSet, auditUniverseCount, auditFailure);
            }
            var affected = Record(scope.Value!, set, universe.Count, screen, marksSent) with
            {
                RepairedBaselineRows = repaired,
                UnmeasuredReason = WhyAnotherParseCannotHelp(last, asked, set.NoRowForms),
                Audit = audit,
            };
            WordBudgetSelection? budgetSelection = null;
            if (!effectiveMaxWords.IsAll && forms.Length > 0)
            {
                var explicitWords = CollectExplicitWords(request, projectConfig, project, database, set);
                var screenDiffers = screen?.Words.Where(w => w.ScreenDiffers).Select(w => w.Form)
                    .ToHashSet(StringComparer.Ordinal);
                HashSet<string>? ambiguous = null;
                HashSet<string>? currentlyParsed = null;
                IReadOnlyDictionary<string, long>? frequencies = null;
                var hints = WordBudgetChangeHints.Empty;
                if (forms.Length > effectiveMaxWords.Count!.Value)
                {
                    var assessments = new AssessmentRepository(database);
                    var tokenJsonNow = System.Text.Json.JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
                    if (assessments.ReadLatestBaselineAssessment(AssessmentKind.Coverage.ToStoredKind(), tokenJsonNow)?.Words is { } priorWords)
                    {
                        ambiguous = [];
                        currentlyParsed = [];
                        foreach (var w in priorWords)
                        {
                            var normalized = AffectedSet.Normalize(w.Word);
                            if ((w.Morphology?.Analyses.Count ?? 0) >= 1) currentlyParsed.Add(normalized);
                            if ((w.Morphology?.Analyses.Count ?? 0) >= 2) ambiguous.Add(normalized);
                        }
                    }
                    try
                    {
                        using var before = BaselineReadScope.Open(baseline.FwDataPath);
                        try
                        {
                            var ops = AffectedRunner.OperationsOf(database, request.ProposalId, before.Cache);
                            if (ops.Succeeded)
                                hints = WordBudgetChangeHints.From(ops.Value!, forms, before: before.Cache);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            ProjectDiagnosticLog.Append(request.FwDataPath,
                                "Trial max-words could not compute tier (b) change hints.", exception);
                        }
                        try
                        {
                            var textIds = CountedTexts.All(before.Cache).Select(t => t.Guid).ToArray();
                            if (textIds.Length > 0)
                            {
                                var merged = new Dictionary<string, long>(StringComparer.Ordinal);
                                foreach (var (word, count) in TextOccurrenceReader.Read(before.Cache, textIds).OccurrencesByWord)
                                {
                                    var key = AffectedSet.Normalize(word);
                                    merged[key] = merged.GetValueOrDefault(key) + count;
                                }
                                frequencies = merged;
                            }
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            ProjectDiagnosticLog.Append(request.FwDataPath,
                                "Trial max-words could not read text word frequencies.", exception);
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        ProjectDiagnosticLog.Append(request.FwDataPath,
                            "Trial max-words could not open the Baseline cache for word-budget hints.", exception);
                    }
                }
                var candidates = forms
                    .Select(form => (form, frequencies is not null && frequencies.TryGetValue(form, out var count) ? count : 0L))
                    .ToArray();
                budgetSelection = WordBudgetSelector.Select(
                    candidates,
                    effectiveMaxWords,
                    explicitWords: explicitWords,
                    changedMatch: hints.ChangedMatch,
                    changeBias: hints.Bias,
                    currentlyParsed: currentlyParsed,
                    screenDiffers: screenDiffers is { Count: > 0 } ? screenDiffers : null,
                    ambiguous: ambiguous is { Count: > 0 } ? ambiguous : null,
                    freeWords: null,
                    seed: request.MaxWordsSeed ?? 0);
                if (budgetSelection.IsLimited)
                {
                    forms = budgetSelection.Selected.Order(StringComparer.Ordinal).ToArray();
                    affected = affected with { MaxWords = budgetSelection.ToReport(saved: false) };
                }
            }
            var canary = budgetSelection is { IsLimited: true }
                ? new CanaryDraw(new TrialCanary(0, Seed(intent, baseline.Token), AffectedSet.Digest([])) { Requested = 0 }, [])
                : Canary(universe, set, forms, intent, baseline.Token, projectConfig.TrialCanary);
            var words = canary.Words.Count == 0 ? forms : [.. forms.Concat(canary.Words).Order(StringComparer.Ordinal)];
            return CommandOutcome<EnqueueTrialRequest>.Success(request with
            {
                Scope = null, Words = words, Limits = parserPath is null ? request.Limits : limits,
                AdoptedNetDetail = resolved?.Detail ?? request.AdoptedNetDetail, FrozenSelection = frozenDefault,
                Affected = affected, Canary = canary.Record, CanaryWords = canary.Words, AuditSetWords = auditSetWords,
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

    private static HashSet<string> CollectExplicitWords(
        EnqueueTrialRequest request,
        ProjectConfiguration configuration,
        SIL.Motif.Contract.Projects.ProjectLocator project,
        MotifDatabase database,
        AffectedSetResult set)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in DeclaredGateWords.Collect(configuration, project, new NamedSelectionRepository(database)))
            result.Add(AffectedSet.Normalize(word));
        foreach (var word in TrialDeclaredWords.Of(request.ExpectedLosses, request.ExpectedGoldDoubled,
                     request.ExpectedCapped, request.ExpectedGain, request.ExpectedOpen,
            request.ExpectedLostReadings))
            result.Add(AffectedSet.Normalize(word));
        if (request.NegativeWords is not null)
            foreach (var word in request.NegativeWords)
                if (!string.IsNullOrWhiteSpace(word))
                    result.Add(AffectedSet.Normalize(word));
        foreach (var row in set.Rows)
            if (row.Sources.Contains(AffectedSet.OperationSource, StringComparer.Ordinal))
                result.Add(AffectedSet.Normalize(row.Form));
        return result;
    }

    // The whole corpus: every word of the Texts and the corpus, with the reason it is.
    private static (AffectedSetResult Set, IReadOnlyList<UniverseWord> Universe, MarkedScreenRun? Screen, int MarksSent) WholeCorpus(
        MotifDatabase database, SIL.Motif.Worker.Baselines.BaselineRecord baseline, IReadOnlyList<SourceWords> corpus, string reason)
    {
        using var before = BaselineReadScope.Open(baseline.FwDataPath);
        var universe = AffectedRunner.CorpusWordsOf(before.Cache, corpus);
        return (AffectedSet.Compute(universe, AffectedMarks.None, null, null, null, reason), universe, null, 0);
    }

    internal static (TrialAffectedAudit Audit, IReadOnlyList<string>? SetWords) BuildAudit(
        AffectedRun? auditRun, AffectedSetResult? auditSet, int universeWords, string? auditFailure)
    {
        if (auditRun is null || auditSet is null)
            return (new TrialAffectedAudit(universeWords, universeWords, null,
                Unavailable + ":" + (auditFailure ?? "unknown")), null);

        var screen = auditRun.Screen;
        var ranRealScreen = screen is not null && screen.Backend == ScreenRecords.Backend;
        var noScreenReason = auditSet.WholeCorpusReason
            ?? (!ranRealScreen ? auditRun.BuiltFrom : null);
        double? screenSeconds = ranRealScreen ? Math.Round(screen!.Seconds, 3) : null;
        var record = new TrialAffectedAudit(auditSet.Rows.Count, universeWords, screenSeconds, noScreenReason)
        {
            Class = auditRun.ScreenClass,
            Backend = ranRealScreen ? screen!.Backend : null,
            Digest = auditSet.WholeCorpusReason is not null ? null : AffectedSet.Digest(auditSet.Rows.Select(row => row.Form)),
        };
        IReadOnlyList<string>? setWords = auditSet.WholeCorpusReason is not null
            ? null
            : [.. auditSet.Rows.Select(row => row.Form)];
        return (record, setWords);
    }

    private static TrialAffected Record(string scope, AffectedSetResult set, int universeWords, MarkedScreenRun? screen, int marksSent)
    {
        var whole = set.WholeCorpusReason is not null;
        var refused = screen?.MarksRefused ?? screen?.Fallbacks.Count ?? 0;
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
