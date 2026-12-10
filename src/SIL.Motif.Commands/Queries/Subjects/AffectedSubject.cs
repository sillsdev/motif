using System.Globalization;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Scripture;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>
/// The <c>affected</c> subject: the words of every Text and every Active corpus, word-list and non-word Source that a Proposal could change the parse of, read from the
/// marked screens of the Baseline and of the grammar after the Proposal. Attribution is one query per operation, so a word names the
/// operation and object its query reached, not the single change inside it.
/// </summary>
internal static class AffectedSubject
{
    /// <summary>The backend a run uses; tests replace it with a canned one.</summary>
    internal static Func<IMarkedScreenSource> Source { get; set; } = MarkedScreenSource.Default;

    private const int OperationsShown = 25;
    private static readonly QueryStateKind[] States = [QueryStateKind.Proposal];

    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output,
        CancellationToken cancellationToken)
    {
        var subject = ReadSubjects.Affected;
        var next = subject.Example;
        if (string.IsNullOrWhiteSpace(request.ProjectPath))
            return SubjectEngine.Refuse<JsonObject>(subject, "affected reads a Proposal of a known project: give --project.", "project", [], next);
        if (request.At is null)
            return SubjectEngine.Refuse<JsonObject>(subject, "affected is the set of one Proposal: give --at <proposalId>.", "at", [], next);
        if (!QueryState.TryParse("at", request.At, States, next, out var state, out var refusal)) return CommandOutcome<JsonObject>.Refused(refusal);
        if (request.BudgetMs is <= 0 or > AffectedBudget.MaximumMs)
            return SubjectEngine.Refuse<JsonObject>(subject, $"--budget-ms is the whole time affected may take, in milliseconds; it must be a whole number from 1 to {AffectedBudget.MaximumMs} (24 hours).", "budget-ms", [], next + " --budget-ms 1800000");
        var plan = SubjectEngine.Plan(subject, query);
        if (!plan.Succeeded) return CommandOutcome<JsonObject>.Refused(plan.Refusal!);
        if (plan.Value!.Group.Count > 0 && output is not null)
            return SubjectEngine.Refuse<JsonObject>(subject, "--out writes rows, never groups; drop --group, or read the groups without --out.", "out", [], next + " --out rows.tsv");

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                BaselineAdvice.Missing("There is no Baseline to read.", request.ProjectPath))),
            (database, project) =>
            {
                // One budget for everything below: the slot wait, both screen sides and the read of their rows.
                using var budget = AffectedBudget.Resolve(request.BudgetMs, new ProjectConfigurationReader().Read(project).AffectedBudgetMs);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
                // Every Active corpus, word-list and non-word Source joins the universe.
                var sourceWords = new List<SourceWords>();
                if (ProjectSources.Declares(request.ProjectPath, null, universe: true))
                {
                    var declared = ProjectSources.ResolveUniverse(request.ProjectPath);
                    if (!declared.Succeeded) return CommandOutcome<JsonObject>.Refused(declared.Refusal!);
                    foreach (var part in declared.Value!.Parts!)
                    {
                        try
                        {
                            var forms = CorpusWordList.LoadMany(CorpusWordList.SplitSources(part.Path), new CorpusOptions(), out _).Words.Select(word => word.Form).ToArray();
                            sourceWords.Add(new SourceWords(part.Id, part.Kind == SourceKind.NonWord ? AffectedSet.NonWord : AffectedSet.Corpus, forms));
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
                        {
                            return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument,
                                $"Source '{part.Id}': {exception.Message}"));
                        }
                    }
                }

                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null || !File.Exists(baseline.FwDataPath))
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        BaselineAdvice.Missing("The project has no usable Baseline yet.", project.FullFwDataPath)));
                CommandOutcome<ProposalAfterGrammar> resolved;
                try { resolved = ProposalAfterGrammar.Resolve(database, project, baseline, state.Value, linked.Token); }
                catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        $"The time budget ({budget.Total}) ran out building the after grammar; raise --budget-ms or set affected-budget-ms."));
                }
                if (!resolved.Succeeded) return CommandOutcome<JsonObject>.Refused(resolved.Refusal!);
                using var after = resolved.Value!;
                using var before = BaselineReadCache.Open(baseline.FwDataPath);
                using var afterCache = BaselineReadCache.Open(after.FwDataPath);
                var operations = OperationsOf(database, state.Value, before.Cache);
                if (!operations.Succeeded) return CommandOutcome<JsonObject>.Refused(operations.Refusal!);
                var marks = AffectedMarks.Compute(operations.Value!, before.Cache, afterCache.Cache);
                var universe = AffectedSet.UniverseOf(LcmWordformCorpus.ExtractForms(before.Cache), sourceWords);
                MarkedScreenRun? screen = null;
                if (marks.Queries.Any() && marks.Unmarkable.FirstOrDefault() is null)
                {
                    ProjectParseLease? parseLease = null;
                    try
                    {
                        if (!budget.Exhausted) parseLease = ProjectParseLease.TryAcquireQueued(database, linked.Token);
                    }
                    catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
                    using var heldLease = parseLease;
                    var spent = budget.Exhausted || budget.Token.IsCancellationRequested;
                    if (parseLease is null && !spent) return CommandOutcome<JsonObject>.Refused(ProjectParseLease.BusyRefusal());
                    if (parseLease is null)
                    {
                        budget.MarkExceeded("setup");
                        screen = new MarkedScreenRun([], [], AffectedBudget.TotalReason, "none (time budget)", 0);
                    }
                    var backend = parseLease is null ? null : Source();
                    try
                    {
                        if (backend is not null) screen = backend.Screen(new MarkedScreenInput(baseline.FwDataPath, after.FwDataPath, marks,
                            [.. universe.Select(word => word.Form)], project.FullFwDataPath) { Budget = budget }, _ => { }, cancellationToken);
                    }
                    catch (AffectedScratchException exception)
                    {
                        return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused, exception.Message));
                    }
                    finally { (backend as IDisposable)?.Dispose(); }
                }
                var set = AffectedSet.Compute(universe, marks, screen, screen is null ? null : BaselineBudgetOf(database, project, baseline.Token), screen is null ? null : LowercaseOf(before.Cache));
                var rows = set.Rows.Select(Row).ToList();
                var result = SubjectEngine.Run(plan.Value, rows);
                if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);
                var header = Header(set, universe, screen, after, Estimate(database, set.Rows.Count), budget);
                return output is null
                    ? CommandOutcome<JsonObject>.Success(SubjectEngine.Page(plan.Value, result.Value!, header))
                    : SubjectRunner.WriteOut(plan.Value, result.Value!, output, header);
            });
    }

    // The kinds a Baseline parse is saved under, measured against the limits a Trial runs under.
    internal static IReadOnlyDictionary<string, BaselineWordBudget> BaselineBudgetOf(MotifDatabase database, ProjectLocator project,
        SIL.Motif.Contract.Baselines.BaselineToken token)
    {
        var repository = new AssessmentRepository(database);
        var limits = JobCommands.ResolveTrialLimits(database, project, null, null)?.Limits;
        return BaselineBudget.Read(
            new[] { AssessmentKind.ParseTime, AssessmentKind.Correctness }.SelectMany(kind => repository.ListBaselineAssessments(kind.ToStoredKind())),
            limits is null ? null : new TrialBudget(limits.PerWordParserWorkLimit.Work, limits.PerWordLimit?.TotalMilliseconds),
            System.Text.Json.JsonSerializer.Serialize(token, SIL.Motif.Contract.MotifJson.CreateOptions()));
    }

    // A Trial that asks for a word also asks for its lowercase form, so that form's parse answers for it too.
    private static Func<string, string?> LowercaseOf(LcmCache cache) => LowercasePass.ForCache(cache).LowercaseOf;

    /// <summary>What the time budget was and spent; <c>exceeded</c> names where it ran out (before, after, rows or slots) or is false.</summary>
    internal static JsonObject BudgetFacts(AffectedBudget budget) => new()
    {
        ["totalMs"] = (long)budget.Total.TotalMilliseconds,
        ["usedMs"] = (long)budget.Elapsed.TotalMilliseconds,
        ["slotWaitMs"] = (long)budget.SlotWait.TotalMilliseconds,
        ["side"] = budget.Phase,
        ["exceeded"] = budget.Exceeded,
        ["exceededDuring"] = budget.ExceededDuring,
    };

    internal static JsonObject BudgetHeader(AffectedSetResult set) => new()
    {
        ["baselineStopped"] = set.StoppedWords,
        ["margin"] = set.MarginWords,
        ["marginAt"] = BaselineBudget.Margin,
    };

    internal static SubjectRow Row(AffectedRow row) => new(row.Form, () => new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
    {
        ["form"] = row.Form,
        ["source"] = new JsonArray([.. row.Sources.Select(item => (JsonNode)item)]),
        ["sources"] = new JsonArray([.. (row.SourceIds ?? []).Select(item => (JsonNode)item)]),
        ["objects"] = new JsonArray([.. row.Objects.Select(item => (JsonNode)item)]),
        ["fallback"] = row.Fallback,
    });

    private static JsonObject Header(AffectedSetResult set, IReadOnlyList<UniverseWord> universe, MarkedScreenRun? screen,
        ProposalAfterGrammar after, JsonObject estimate, AffectedBudget budget)
    {
        var operations = new JsonArray([.. set.Operations.Take(OperationsShown).Select(item => (JsonNode)new JsonObject
        {
            ["object"] = item.Operation, ["kind"] = item.Kind, ["disposition"] = item.Disposition, ["reason"] = item.Reason, ["words"] = item.Words,
        })]);
        var fallbacks = new JsonArray([.. set.Fallbacks.Select(item => (JsonNode)new JsonObject
            { ["query"] = item.Query, ["side"] = item.Side, ["code"] = item.Code })]);
        var header = new JsonObject
        {
            ["at"] = after.TracedAgainst,
            ["atLabel"] = after.BuiltFrom,
            ["universe"] = new JsonObject
            {
                ["words"] = universe.Count,
                ["texts"] = universe.Count(word => word.Sources.Contains(AffectedSet.Texts)),
                ["corpus"] = universe.Count(word => word.Sources.Contains(AffectedSet.Corpus)),
                ["nonWord"] = universe.Count(word => word.Sources.Contains(AffectedSet.NonWord)),
                ["bySource"] = new JsonObject(universe.SelectMany(word => word.SourceIds ?? []).GroupBy(id => id, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => KeyValuePair.Create(group.Key, (JsonNode?)group.Count()))),
            },
            ["affected"] = new JsonObject
            {
                ["words"] = set.Rows.Count,
                ["digest"] = AffectedSet.Digest(set.Rows.Select(row => row.Form)),
                ["digestOf"] = AffectedSet.DigestNormalization,
                ["wholeCorpus"] = set.WholeCorpusReason is not null,
                ["wholeCorpusReason"] = set.WholeCorpusReason,
                ["budget"] = BudgetHeader(set),
            },
            ["screen"] = screen?.Backend ?? "none needed",
            ["operations"] = operations,
            ["estimate"] = estimate,
            ["timeBudget"] = BudgetFacts(budget),
        };
        if (set.Operations.Count > OperationsShown) header["operationsNotShown"] = set.Operations.Count - OperationsShown;
        if (fallbacks.Count > 0) header["fallbacks"] = fallbacks;
        if (screen?.FailureDetail is { Length: > 0 } detail) header["screenDetail"] = detail;
        if (screen is { EnvGates.Count: > 0 })
            header["envGate"] = new JsonArray([.. screen.EnvGates.Select(gate => (JsonNode)new JsonObject
                { ["query"] = gate.Query, ["side"] = gate.Side, ["status"] = gate.Status, ["reason"] = gate.Reason })]);
        return header;
    }

    // Without a stored ParseTime Assessment it says so and guesses nothing.
    private static JsonObject Estimate(MotifDatabase database, int affected)
    {
        decimal? perWord = null;
        try
        {
            var repository = new AssessmentRepository(database);
            var latest = repository.ListByKind(AssessmentKind.ParseTime.ToStoredKind()).LastOrDefault();
            var timed = (latest is null ? null : repository.Get(latest.AssessmentId))?.Words?.Where(word => word.ElapsedMs is > 0).ToArray();
            if (timed is { Length: > 0 }) perWord = timed.Average(word => (decimal)word.ElapsedMs!.Value);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException) { }
        var estimate = new JsonObject { ["affectedWords"] = affected, ["basis"] = perWord is null ? "no stored parse time" : "baseline parse time" };
        if (perWord is { } each)
        {
            estimate["msPerWord"] = Math.Round((double)each, 3);
            estimate["seconds"] = Math.Round((double)(each * affected / 1000m), 1);
        }
        return estimate;
    }

    // Unapplied prerequisites first, then the Proposal, in run order.
    internal static CommandOutcome<IReadOnlyList<OperationEnvelope>> OperationsOf(MotifDatabase database, string proposalId, LcmCache baseline)
    {
        try
        {
            var repository = new ProposalRepository(database);
            var normalized = ProposalCommands.NormalizeId(proposalId);
            var record = repository.Get(CanonicalId.Parse(normalized));
            if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(normalized));
            var proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
            var applied = ProjectAppliedLog.ReadAll(baseline).Select(entry => entry.ProposalId).ToArray();
            var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                repository.FreezePrerequisites(proposal).Select(item => item.Validate()).ToArray(), applied);
            return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Success(
                [.. plan.Prerequisites.SelectMany(item => item.Operations), .. plan.Requested.Operations]);
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException and not OperationCanceledException)
        {
            return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
    }
}
