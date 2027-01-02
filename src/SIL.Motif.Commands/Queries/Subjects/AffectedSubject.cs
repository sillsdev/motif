using System.Globalization;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands.Review;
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
    internal static readonly TestHook<Func<IMarkedScreenSource>> Source = new();

    internal static IMarkedScreenSource OpenSource() => (Source.Value ?? MarkedScreenSource.Default)();

    private const int OperationsShown = 25;
    private static readonly QueryStateKind[] States = [QueryStateKind.Proposal];

    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output, Actor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var subject = ReadSubjects.Affected;
        var next = subject.Example;
        if (string.IsNullOrWhiteSpace(request.ProjectPath))
            return SubjectEngine.Refuse<JsonObject>(subject, "affected reads a Proposal of a known project: give --project.", "project", [], next);
        if (request.At is null)
            return SubjectEngine.Refuse<JsonObject>(subject, "affected is the set of one Proposal: give --at <proposalId>.", "at", [], next);
        if (!QueryState.TryParse("at", request.At, States, next, out var state, out var refusal)) return CommandOutcome<JsonObject>.Refused(refusal);
        if (request.BudgetMs is <= 0 or > AffectedBudget.MaximumMs)
            return SubjectEngine.Refuse<JsonObject>(subject, $"--budget-ms is the whole time affected may take, in milliseconds; it must be a whole number from 1 to {AffectedBudget.MaximumMs} (24 hours).", "budget-ms", [], next + " --budget-ms 1800000");
        var scope = TrialAffectedFreeze.ScopeOf(request.Scope);
        if (!scope.Succeeded) return CommandOutcome<JsonObject>.Refused(scope.Refusal!);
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
                // Every Active corpus, word-list and non-word Source joins the universe; a row names its Sources.
                var sourcesRead = AffectedRunner.SourcesOf(request.ProjectPath);
                if (!sourcesRead.Succeeded) return CommandOutcome<JsonObject>.Refused(sourcesRead.Refusal!);
                var corpus = sourcesRead.Value!;

                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null || !File.Exists(baseline.FwDataPath))
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        BaselineAdvice.Missing("The project has no usable Baseline yet.", project.FullFwDataPath)));
                var activePlan = plan.Value!;
                if (ScriptSpellingLookup.NamesWhereWord(query.Where, "form"))
                {
                    var scriptIndex = ScriptSpellingLookup.ReadIndex(database, project);
                    if (!scriptIndex.Succeeded) return CommandOutcome<JsonObject>.Refused(scriptIndex.Refusal!);
                    var resolvedWhere = ScriptSpellingLookup.ResolveWhereWords(scriptIndex.Value!, query.Where, "form", keepNamed: true);
                    if (!resolvedWhere.Succeeded) return CommandOutcome<JsonObject>.Refused(resolvedWhere.Refusal!);
                    if (resolvedWhere.Value != query.Where)
                    {
                        var replanned = SubjectEngine.Plan(subject, query with { Where = resolvedWhere.Value });
                        if (!replanned.Succeeded) return CommandOutcome<JsonObject>.Refused(replanned.Refusal!);
                        activePlan = replanned.Value!;
                    }
                }
                var limits = JobCommands.ResolveTrialLimits(database, project, null, null)?.Limits;
                var computed = AffectedRunner.Compute(database, project, baseline, state.Value, corpus, limits, budget, false, false, cancellationToken,
                    scope: scope.Value!);
                if (!computed.Succeeded) return CommandOutcome<JsonObject>.Refused(computed.Refusal!);
                var (set, universe, screen) = (computed.Value!.Set, computed.Value.Universe, computed.Value.Screen);
                var rows = set.Rows.Select(Row).ToList();
                var result = SubjectEngine.Run(activePlan, rows);
                if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);
                var header = Header(set, universe, screen, computed.Value.TracedAgainst, computed.Value.BuiltFrom, Estimate(database, set.Rows.Count), budget);
                // Counted as a Trial counts it, without words only the default Selection's excluded Texts hold.
                var kept = TrialAffectedFreeze.ExcludeDefaultSelection(database, project, universe, set);
                header["affected"]!["noBaselineRow"] = (kept.Succeeded ? kept.Value!.Set : set).NoRowWords;
                header["trial"] = FrozenBy(database, project, state.Value, AffectedSet.Digest(set.Rows.Select(row => row.Form)));
                return output is null
                    ? CommandOutcome<JsonObject>.Success(SubjectEngine.Page(activePlan, result.Value!, header))
                    : SubjectRunner.WriteOut(activePlan, result.Value!, output, actor, header);
            });
    }

    // What the newest Trial of this Proposal froze, and whether the set read now is the one it measured.
    private static JsonNode? FrozenBy(MotifDatabase database, ProjectLocator project, string proposalId, string liveDigest)
    {
        var trial = Trials.LatestFor(database, project, proposalId);
        if (trial?.Affected is not { } frozen) return null;
        return new JsonObject
        {
            ["jobId"] = trial.JobId, ["universe"] = frozen.Universe, ["words"] = frozen.Count, ["digest"] = frozen.Digest,
            ["agrees"] = string.Equals(frozen.Digest, liveDigest, StringComparison.Ordinal),
        };
    }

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
        ["form"] = OutputText.Nfc(row.Form),
        ["source"] = new JsonArray([.. row.Sources.Select(item => (JsonNode)item)]),
        ["sources"] = new JsonArray([.. (row.SourceIds ?? []).Select(item => (JsonNode)item)]),
        ["objects"] = new JsonArray([.. row.Objects.Select(item => (JsonNode)item)]),
        ["fallback"] = row.Fallback,
    });

    private static JsonObject Header(AffectedSetResult set, IReadOnlyList<UniverseWord> universe, MarkedScreenRun? screen,
        string tracedAgainst, string builtFrom, JsonObject estimate, AffectedBudget budget)
    {
        var operations = new JsonArray([.. set.Operations.Take(OperationsShown).Select(item => (JsonNode)new JsonObject
        {
            ["object"] = item.Operation, ["kind"] = item.Kind, ["disposition"] = item.Disposition, ["reason"] = item.Reason, ["words"] = item.Words,
        })]);
        var fallbacks = new JsonArray([.. set.Fallbacks.Select(item => (JsonNode)new JsonObject
            { ["query"] = item.Query, ["side"] = item.Side, ["code"] = item.Code })]);
        var header = new JsonObject
        {
            ["at"] = tracedAgainst,
            ["atLabel"] = builtFrom,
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
        if (set.WholeCorpusOperationId is { Length: > 0 } unmarkableOpId)
            header["affected"]!["wholeCorpusOperationId"] = unmarkableOpId;
        if (set.WholeCorpusDetail is { Length: > 0 } unmarkableDetail)
            header["affected"]!["wholeCorpusDetail"] = unmarkableDetail;
        if (fallbacks.Count > 0) header["fallbacks"] = fallbacks;
        if (screen?.Cost is { } cost)
            header["screenCost"] = System.Text.Json.JsonSerializer.SerializeToNode(cost with { Class = null, Share = null, Skips = null },
                SIL.Motif.Contract.MotifJson.CreateOptions());
        if (screen?.FailureDetail is { Length: > 0 } detail) header["screenDetail"] = detail;
        if (screen is { EnvGates.Count: > 0 })
            header["envGate"] = new JsonArray([.. screen.EnvGates.Select(gate => (JsonNode)new JsonObject
                { ["query"] = gate.Query, ["side"] = gate.Side, ["status"] = gate.Status, ["reason"] = gate.Reason })]);
        return header;
    }

    // Without a stored Coverage Assessment it says so and guesses nothing.
    internal static JsonObject Estimate(MotifDatabase database, int affected)
    {
        decimal? perWord = null;
        try
        {
            var repository = new AssessmentRepository(database);
            perWord = repository.ReadNewestWordElapsedMean(AssessmentKind.Coverage.ToStoredKind());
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
}
