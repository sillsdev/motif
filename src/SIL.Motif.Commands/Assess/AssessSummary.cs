using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Commands.Assess;

/// <summary>
/// The small rendering of an Assessment: counts first, then one page of words. The agent tool and the CLI's
/// <c>--summary</c> both use it, so a large word list costs a page, not the whole list.
/// </summary>
public static class AssessSummary
{
    /// <summary>
    /// The scope line of an Assessment that scored only a caller's word list, such as <c>scored 500 listed words</c>;
    /// null when the run also read Texts, all wordforms or a retry, whose scope is the Selection's own.
    /// </summary>
    public static string? Scope(AssessCommandResponse response) =>
        response.SelectionDescriptor is { PastedWords.Count: > 0, AllWordforms: false, RetryFailed: false, RetryWorkOver: null } descriptor &&
        descriptor.TextIds.Count == 0
            ? $"scored {response.Selection.Words.Count} listed words" : null;

    /// <summary>The most stopped words a summary or a text report names; the rest are counted and read with a query.</summary>
    public const int StoppedWordsShown = 25;

    /// <summary>The words whose search stopped at a limit (work, time or memory), first <see cref="StoppedWordsShown"/> in order.</summary>
    /// <param name="Total">How many words stopped.</param>
    /// <param name="Words">The first words that stopped, each with the limit that stopped it when known.</param>
    public sealed record StoppedWordList(int Total, IReadOnlyList<(string Word, string? StoppedBy)> Words);

    /// <summary>Names the words that stopped at a limit; null when none did.</summary>
    public static StoppedWordList? Stopped(IReadOnlyList<AssessmentWordResult> words)
    {
        var stopped = words.Where(row => row.IsIncomplete).ToArray();
        return stopped.Length == 0 ? null
            : new StoppedWordList(stopped.Length, [.. stopped.Take(StoppedWordsShown).Select(row => (row.Word, row.StoppedBy))]);
    }

    private static JsonObject? StoppedNode(IReadOnlyList<AssessmentWordResult> words) => Stopped(words) is not { } list ? null : new JsonObject
    {
        ["total"] = list.Total,
        ["words"] = new JsonArray(list.Words.Select(row => (JsonNode)new JsonObject
            { ["word"] = row.Word, ["stoppedBy"] = row.StoppedBy }).ToArray()),
    };

    /// <summary>Projects a complete Assessment response without publishing unpaired parser costs.</summary>
    public static JsonObject Full(AssessCommandResponse response) => Full(response, Math.Clamp(Environment.ProcessorCount, 1, 8));

    internal static JsonObject Full(AssessCommandResponse response, int degree)
    {
        var result = ProjectionJson.ToNode(new
        {
            response.Baseline, response.Selection, response.AssessmentIds, response.SummaryMarkdown,
            response.InvocationId, response.SelectionDescriptor, response.Counts, response.InputWords, response.LowercaseWords,
            response.Measurements,
            response.TimingOverrideAssessmentIds, response.CompletionSummary, response.CorrectnessStatus,
            response.GrammarWarnings, response.CorpusWritingSystemWarning,
            response.PerWordTimeLimitMs, response.PerWordParserWorkLimit, response.SecondPass,
            response.Population,
        })!.AsObject();
        result["words"] = DetailedWords(response.Words, degree);
        if (StoppedNode(response.Words) is { } stopped) result["stoppedWords"] = stopped;
        if (Scope(response) is { } scope) result["scope"] = scope;
        if (response.ParseLimit is { } parseLimit) result["parseLimit"] = ProjectionJson.ToNode(parseLimit);
        if (response.NoStore)
        {
            result["noStore"] = true;
            result["projectRevision"] = response.Baseline.Token.BundleDigest;
        }
        return result;
    }

    /// <summary>Projects a Trial and its word evidence without unpaired parser costs.</summary>
    public static JsonObject Trial(TrialRecord trial)
    {
        var result = ProjectionJson.ToNode(new
        {
            trial.JobId, trial.ProposalId, trial.IntentDigest, trial.Baseline, trial.DryRun, trial.AssessmentIds,
            trial.Words, trial.AllWords, trial.Limits, trial.Status, trial.CompletedUtc, trial.Freshness,
            trial.Label, trial.GrammarCheckId, trial.Work, trial.GrammarCheckWarning, trial.DroppedGrammar,
            trial.Clean, trial.WordScope, trial.Standing, trial.DroppedGrammarNotChecked,
            trial.Sample, trial.SampleWords, trial.WordListDigest, trial.Population, trial.Build,
        })!.AsObject();
        if (trial.TakenOver is { } takenOver) result["takenOver"] = ProjectionJson.ToNode(takenOver);
        result["wordResults"] = DetailedWords(trial.WordResults, Math.Clamp(Environment.ProcessorCount, 1, 8));
        return result;
    }

    /// <summary>
    /// The page of a just-finished run. With no <paramref name="limit"/> the page holds as many words as fit the 8 KB read budget;
    /// a limit given is exact.
    /// </summary>
    public static JsonObject Page(AssessCommandResponse response, int offset, int? limit, bool detailed)
    {
        var measured = response.Measurements.FirstOrDefault(m => m.Kind == "Coverage")?.AssessmentId
            ?? response.AssessmentIds.FirstOrDefault();
        var build = Builder(measured, response.Words, response.InvocationId, offset, detailed);
        return Fit(limit, rows =>
        {
            var page = WithRows(build(Math.Max(1, rows)));
            if (Scope(response) is { } scope) page["scope"] = scope;
            if (response.PerWordTimeLimitMs is { } timeLimitMs) page["perWordTimeLimitMs"] = timeLimitMs;
            page["perWordParserWorkLimit"] = ProjectionJson.ToNode(response.PerWordParserWorkLimit);
            if (response.SecondPass is { } secondPass) page["secondPass"] = ProjectionJson.ToNode(secondPass);
            if (response.Population is { } population) page["population"] = ProjectionJson.ToNode(population);
            if (response.ParseLimit is { } parseLimit) page["parseLimit"] = ProjectionJson.ToNode(parseLimit);
            if (response.CorpusWritingSystemWarning is { } warning) page["corpusWritingSystemWarning"] = warning;
            if (response.NoStore)
            {
                page["noStore"] = true;
                page["projectRevision"] = response.Baseline.Token.BundleDigest;
                page["baselineToken"] = ProjectionJson.ToNode(response.Baseline.Token);
            }
            return page;
        });
    }

    /// <summary>The page of a stored Assessment's words, read back by its id; with no <paramref name="limit"/> it fills the 8 KB read budget.</summary>
    public static JsonObject PageStored(string assessmentId, IReadOnlyList<AssessedWord> words, int offset,
        int? limit, bool detailed)
    {
        var build = Builder(assessmentId, words.Select(AssessmentWordRows.FromRecorded).ToArray(), null, offset, detailed);
        return Fit(limit, count => WithRows(build(Math.Max(1, count))));
    }

    /// <summary>The same page apart from its rows, which are built one at a time; with no <paramref name="limit"/> it is every row from the offset.</summary>
    internal static (JsonObject Header, IEnumerable<JsonNode> Rows, int Count) StoredRows(string assessmentId,
        IReadOnlyList<AssessedWord> words, int offset, int? limit, bool detailed) =>
        Builder(assessmentId, words.Select(AssessmentWordRows.FromRecorded).ToArray(), null, offset, detailed)(
            limit ?? int.MaxValue);

    private static JsonObject WithRows((JsonObject Header, IEnumerable<JsonNode> Rows, int Count) page)
    {
        page.Header["words"] = new JsonArray(page.Rows.ToArray());
        return page.Header;
    }

    private static JsonObject Fit(int? limit, Func<int, JsonObject> page) =>
        limit is { } rows ? page(rows) : SIL.Motif.Contract.Query.Subjects.ReadBudget.Fit(SIL.Motif.Contract.Responses.ResultPaging.MaxLimit, page, reserve: SIL.Motif.Contract.Query.Subjects.ReadBudget.EnvelopeReserve);

    /// <summary>Counts recorded words using the same outcome categories as an Assessment response.</summary>
    public static AssessmentCounts Counts(IReadOnlyList<AssessedWord> words) =>
        AssessmentCounts.Of(words.Select(AssessmentWordRows.FromRecorded));

    /// <summary>Projects a recorded word without publishing unpaired parser costs.</summary>
    public static JsonNode StoredWord(AssessedWord word)
    {
        var result = Detailed(AssessmentWordRows.FromRecorded(word)).AsObject();
        result["analyses"] = ProjectionJson.ToNode(word.Analyses);
        return result;
    }

    // The counts and work shares are read once; each call cuts a page.
    private static Func<int, (JsonObject Header, IEnumerable<JsonNode> Rows, int Count)> Builder(string? assessmentId, IReadOnlyList<AssessmentWordResult> words,
        string? invocationId, int offset, bool detailed)
    {
        offset = Math.Max(0, offset);
        var counts = ProjectionJson.ToNode(AssessmentCounts.Of(words));
        var inputWords = words.Count(row => row.LowercaseOf is null);
        var lowercaseWords = words.Count(row => row.LowercaseOf is not null);
        var stopped = StoppedNode(words);
        var shares = WorkShares(words);
        return limit =>
        {
            var count = Math.Clamp(words.Count - offset, 0, limit);
            var end = offset + count;
            var result = new JsonObject
            {
                ["counts"] = counts?.DeepClone(),
                ["assessment"] = assessmentId,
                ["showing"] = count == 0 ? $"showing 0 of {words.Count}" : $"showing {offset + 1}-{end} of {words.Count}",
                ["offset"] = offset,
                ["total"] = words.Count,
                ["inputWords"] = inputWords,
                ["lowercaseWords"] = lowercaseWords,
                ["nextCursor"] = SIL.Motif.Contract.Responses.ResultPaging.NextCursor(offset, count, words.Count),
            };
            if (!string.IsNullOrEmpty(invocationId)) result["invocation"] = invocationId;
            if (stopped is not null) result["stoppedWords"] = stopped.DeepClone();
            var rows = Enumerable.Range(offset, count).Select(at =>
                detailed ? Detailed(words[at], shares.After[at]) : Concise(words[at], shares.After[at]));
            return (result, rows, count);
        };
    }

    /// <summary>The detailed rows, each with its percentage of the run's parser work.</summary>
    private static JsonArray DetailedWords(IReadOnlyList<AssessmentWordResult> words, int degree)
    {
        var shares = WorkShares(words);
        // Each word's node is independent of the others, so they are built in parallel and kept in order.
        try
        {
            return new JsonArray(words.AsParallel().AsOrdered().WithDegreeOfParallelism(degree).Select((row, index) =>
            {
                var node = Detailed(row, shares.After[index]);
                if (shares.Before[index] is { } before) node["baselineWorkSharePercent"] = before;
                if (shares.After[index] is { } after && shares.Before[index] is { } was)
                    node["workSharePointsDelta"] = Math.Round(after - was, ShareDigits);
                return node;
            }).ToArray());
        }
        catch (AggregateException failure) when (failure.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerExceptions[0]).Throw();
            throw;
        }
    }

    private const int ShareDigits = 2;

    /// <summary>Each word's percent of the run's total work, per side.</summary>
    private static (double?[] After, double?[] Before) WorkShares(IReadOnlyList<AssessmentWordResult> words) =>
        (Shares(words, word => word.ParserWork), Shares(words, word => word.BaselineWorkUnits));

    private static double?[] Shares(IReadOnlyList<AssessmentWordResult> words, Func<AssessmentWordResult, long?> work)
    {
        var total = words.Sum(word => (decimal)(work(word) ?? 0));
        return total <= 0 || words.Any(word => work(word) is null) ? new double?[words.Count]
            : words.Select(word => work(word) is { } own ? (double?)Math.Round((double)(own * 100m / total), ShareDigits) : null).ToArray();
    }

    private static JsonNode Concise(AssessmentWordResult row, double? workShare)
    {
        var node = new JsonObject { ["word"] = row.Word, ["outcome"] = row.Outcome };
        if (row.LowercaseOf is { } lowercaseOf) node["lowercaseOf"] = lowercaseOf;
        if (row.StoppedBy is { } stoppedBy) node["stoppedBy"] = stoppedBy;
        if (workShare is { } share) node["workSharePercent"] = share;
        if (row.Outcome == "analysed")
        {
            node["reading"] = AssessmentCounts.IsAccepted(row) ? "accepted" : "guess-only";
            node["readings"] = row.Morphology?.Analyses.Count ?? 0;
        }
        return node;
    }

    private static JsonObject Detailed(AssessmentWordResult row, double? workShare = null) => ProjectionJson.ToNode(new
    {
        row.Word, row.LowercaseOf, row.WordWritingSystem, row.Outcome, row.IsIncomplete, row.CompletionStatus,
        row.Comparison, row.AnalysisComparison, row.StoredAnalysesAvailable,
        Morphology = row.Morphology is { } evidence ? new
        {
            evidence.Schema, evidence.Index, evidence.Word, evidence.Capped, evidence.TimedOut,
            evidence.InvalidShape, evidence.Analyses, evidence.Unavailable, evidence.Refusal,
        } : null,
        row.Readings, row.StoredAnalyses, row.TryWordLink, row.HasNoWordform, row.Correctness,
        row.ReadingGrades, row.ProjectStanding, row.MissedApproved, row.ExpectedAnalysis,
        row.StoppedBy, row.Origin, row.OccurrenceCount, row.FixFirst, row.HasUnavailableEvidence,
        row.EvidenceStatus, row.CorrectnessStatus,
        WorkSharePercent = workShare,
    })!.AsObject();
}
