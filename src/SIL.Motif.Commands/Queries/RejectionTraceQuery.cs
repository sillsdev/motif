using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using System.Globalization;
using System.Text.Json;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Explains one parse by asking the PanGloss that parses to say where each candidate path stopped, then naming the
/// grammar objects in Motif's canonical ids. It reads the project and changes nothing; it never runs a tracing
/// parser of its own.
/// </summary>
public static class RejectionTraceQuery
{
    private const string ErrorLinePrefix = "PANGLOSS_DIAGNOSTIC_ERROR ";
    private const int MaxWordScalars = 256;

    /// <summary>Traces one word against the Baseline or a Trial copy with the located parser.</summary>
    public static CommandOutcome<RejectionTraceResponse> Parse(
        ParseTraceRequest request, CancellationToken cancellationToken = default) =>
        Parse(request, PanGlossExecutable.TryLocate(), cancellationToken);

    /// <summary>Traces one word with an explicitly selected parser.</summary>
    public static CommandOutcome<RejectionTraceResponse> Parse(
        ParseTraceRequest request, string? parserPath, CancellationToken cancellationToken = default, Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request.Word, request.At, request.MaxPaths, request.WordTimeoutMs) is { } invalid) return invalid;
        using var invoker = new PanGlossInvoker(parserPath).ForProject(request.ProjectPath);
        return Parse(request, invoker, cancellationToken, notice);
    }

    internal static CommandOutcome<RejectionTraceResponse> Parse(
        ParseTraceRequest request, IPanGlossInvoker invoker, CancellationToken cancellationToken, Action<string>? notice = null)
    {
        if (Check(request.Word, request.At, request.MaxPaths, request.WordTimeoutMs) is { } invalid) return invalid;
        var maxPaths = request.MaxPaths ?? RejectionTraceLimits.DefaultMaxPaths;
        var proposalId = ProposalOf(request.At);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, TracedGrammar.NoBaseline<RejectionTraceResponse>(request.ProjectPath), (database, project) =>
        {
            var resolvedWord = ScriptSpellingLookup.ResolveWord(database, project, request.Word);
            if (!resolvedWord.Succeeded) return CommandOutcome<RejectionTraceResponse>.Refused(resolvedWord.Refusal!);
            var word = resolvedWord.Value!;
            var leaseWait = Contention.AwaitParseLease(database, Contention.Budgets.ProjectParseQueued(), cancellationToken);
            if (leaseWait is ContentionWait<ProjectParseLease>.Refused busy)
                return CommandOutcome<RejectionTraceResponse>.Refused(busy.Refusal);
            using var parseLease = ((ContentionWait<ProjectParseLease>.Held)leaseWait).Lease;
            var resolved = TracedGrammar.Resolve(database, project, proposalId, cancellationToken, notice);
            if (!resolved.Succeeded) return CommandOutcome<RejectionTraceResponse>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            ResolvedWorkLimit workLimit;
            try
            {
                workLimit = ProjectWorkLimit.ForTrace(database, project, traced.LimitTrialJobId);
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<RejectionTraceResponse>.Refused(ProjectWorkLimit.InvalidConfiguration(project, exception));
            }
            parseLease.Release();
            var wordTimeoutMs = request.WordTimeoutMs ?? PanGlossRequest.WhyNot.SequenceTimeoutMs;
            var answered = Run(invoker, traced.FwDataPath, request.ProjectPath, word, maxPaths,
                traced.Described, cancellationToken, workLimit.Limit, wordTimeoutMs);
            if (!answered.Succeeded) return answered;
            var refined = RefineDepthNote(answered.Value!, invoker, traced.FwDataPath, word, workLimit.Limit, wordTimeoutMs, cancellationToken);
            var noted = WithLimitNote(refined, workLimit);
            return CommandOutcome<RejectionTraceResponse>.Success(request.MorphLine ? MorphLineProjection.Add(noted, traced.FwDataPath) : noted);
        });
    }

    // Names only the active before-compounding option(s) and avoids offering --expect-capped when the quick screen reports no analysis.
    private static RejectionTraceResponse RefineDepthNote(
        RejectionTraceResponse response, IPanGlossInvoker invoker, string grammarPath, string word,
        ParserWorkLimit workLimit, int wordTimeoutMs, CancellationToken cancellationToken)
    {
        if (!response.Search.StopReasons.Contains(RejectionTraceSearch.DepthStopReason)) return response;
        var (deriveOn, inflectOn) = ReadBeforeCompoundingOptions(grammarPath);
        var screenedNoAnalysis = ScreenedReportsNoAnalysis(invoker, grammarPath, word, workLimit, wordTimeoutMs, cancellationToken);
        var replacement = ParseEnding.DepthWayOutFor(deriveOn, inflectOn, offerExpectCapped: !screenedNoAnalysis) +
            (screenedNoAnalysis
                ? " The parser's quick check already reports no analysis for this word, so --expect-capped would report declared-capped-but-parsed."
                : "");
        var notes = response.Notes
            .Select(note => note.Contains(ParseEnding.DepthWayOut, StringComparison.Ordinal)
                ? note.Replace(ParseEnding.DepthWayOut, replacement, StringComparison.Ordinal)
                : note)
            .ToArray();
        return response with { Notes = notes };
    }

    private static (bool DeriveOn, bool InflectOn) ReadBeforeCompoundingOptions(string grammarPath)
    {
        try
        {
            using var cache = new FwDataProjectLoader().LoadLiveReadCache(grammarPath);
            var morphData = cache.LangProject.MorphologicalDataOA;
            var parameters = morphData?.ParserParameters;
            var rules = morphData?.CompoundRulesOS;
            if (rules is null || rules.Count == 0) return (true, true);
            var derive = false;
            var inflect = false;
            foreach (var rule in rules)
            {
                derive |= CompoundRuleBeforeCompoundingParserParameters.Read(
                    parameters, rule.Guid, BeforeCompoundingOption.DeriveBeforeCompounding);
                inflect |= CompoundRuleBeforeCompoundingParserParameters.Read(
                    parameters, rule.Guid, BeforeCompoundingOption.InflectBeforeCompounding);
            }
            return derive || inflect ? (derive, inflect) : (true, true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (true, true);
        }
    }

    private static bool ScreenedReportsNoAnalysis(
        IPanGlossInvoker invoker, string grammarPath, string word, ParserWorkLimit workLimit,
        int wordTimeoutMs, CancellationToken cancellationToken)
    {
        try
        {
            var timeout = TimeSpan.FromMilliseconds(Math.Max(1000, wordTimeoutMs));
            var request = new PanGlossRequest.Batch(grammarPath, [word], timeout, PerWordParserWorkLimit: workLimit)
            {
                CollectAnalyses = true,
                ScreenFirst = true,
            };
            var outcome = invoker.RunAsync(request, "rejection-trace-screen:" + word, cancellationToken)
                .GetAwaiter().GetResult();
            if (outcome is not PanGlossOutcome.Completed { MorphologyOutput: { Length: > 0 } output }) return false;
            var rows = ParseMorphEvidence.Read(output, [word]);
            return rows.Count == 1 && !rows[0].Capped && !rows[0].DepthCapped && rows[0].Analyses.Count == 0;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>The response with a note saying which work limit the parser ran under.</summary>
    internal static RejectionTraceResponse WithLimitNote(RejectionTraceResponse response, ResolvedWorkLimit workLimit) =>
        response with { Notes = [.. response.Notes, .. WorkUsedNote(response, workLimit), "Traced under " + workLimit.Describe() + "."] };

    /// <summary>The percent of the work limit a finished word used.</summary>
    private static IEnumerable<string> WorkUsedNote(RejectionTraceResponse response, ResolvedWorkLimit workLimit)
    {
        if (response.Search.WorkLimitReached || response.Search.WorkUnits is not { } used ||
            workLimit.Limit.Work is not { } limit || limit <= 0) yield break;
        var percent = Math.Round((decimal)used * 100m / limit, 2);
        yield return "Traced: used " + percent.ToString("0.##", CultureInfo.InvariantCulture) + "% of the work limit.";
    }

    /// <summary>Runs the capture on an exact grammar and projects it; the seam the tests drive without a project.</summary>
    internal static CommandOutcome<RejectionTraceResponse> Run(
        IPanGlossInvoker invoker, string grammarPath, string projectPath, string word, int maxPaths,
        string tracedAgainst, CancellationToken cancellationToken, ParserWorkLimit? workLimit = null, int? wordTimeoutMs = null)
    {
        return RunDescribed(invoker, grammarPath, projectPath, word, maxPaths, tracedAgainst, cancellationToken, workLimit, wordTimeoutMs).Result;
    }

    /// <summary>
    /// Runs the capture like <see cref="Run"/> and also returns the rejection reasons the parser's description lists,
    /// or null when it lists none, so a caller can tell a reason the parser never records from one it did not meet.
    /// </summary>
    internal static (CommandOutcome<RejectionTraceResponse> Result, IReadOnlyList<string>? DescribedRejectReasons) RunDescribed(
        IPanGlossInvoker invoker, string grammarPath, string projectPath, string word, int maxPaths,
        string tracedAgainst, CancellationToken cancellationToken, ParserWorkLimit? workLimit = null, int? wordTimeoutMs = null)
    {
        var outcome = invoker.RunAsync(TraceRequest(grammarPath, word, maxPaths, workLimit, wordTimeoutMs),
            "rejection-trace:" + word, cancellationToken).GetAwaiter().GetResult();
        return Describe(outcome, projectPath, word, maxPaths, tracedAgainst);
    }

    /// <summary>The parser request that traces one word on an exact grammar.</summary>
    internal static PanGlossRequest TraceRequest(string grammarPath, string word, int maxPaths, ParserWorkLimit? workLimit,
        int? wordTimeoutMs = null) =>
        new PanGlossRequest.RejectionTrace(grammarPath, word, maxPaths) { WorkLimit = workLimit, WordTimeoutMs = wordTimeoutMs };

    /// <summary>Projects a finished capture as <see cref="RunDescribed"/> does.</summary>
    internal static (CommandOutcome<RejectionTraceResponse> Result, IReadOnlyList<string>? DescribedRejectReasons) Describe(
        PanGlossOutcome outcome, string projectPath, string word, int maxPaths, string tracedAgainst) =>
        (Shape(outcome, projectPath, word, maxPaths, tracedAgainst),
            (outcome as PanGlossOutcome.Completed)?.DescribedRejectReasons);

    internal static CommandOutcome<RejectionTraceResponse> Shape(
        PanGlossOutcome outcome, string projectPath, string word, int maxPaths, string tracedAgainst)
    {
        if (SlotsBusyRefusal.For(outcome, projectPath) is { } busy)
            return CommandOutcome<RejectionTraceResponse>.Refused(busy);
        switch (outcome)
        {
            case PanGlossOutcome.Completed completed:
                if (!RejectionTraceDocument.TryRead(completed.Output, out var document, out var error))
                    return Refuse(RefusalCodes.ExplainPathsMalformed, FailureReason.Refused,
                        "PanGloss's rejection trace could not be read: " + error);
                if (document!.Footer.TryGetProperty("status", out var status) && status.GetString() != "complete")
                    return Refuse(RefusalCodes.ExplainPathsCaptureLimit, FailureReason.Refused,
                        "PanGloss did not finish the rejection trace" + FooterError(document.Footer) + ".");
                return CommandOutcome<RejectionTraceResponse>.Success(
                    RejectionTraceProjection.Project(document, word, tracedAgainst, maxPaths));
            case PanGlossOutcome.Cancelled:
                return Refuse(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled, "The trace was cancelled.");
            case PanGlossOutcome.MemoryLimit memory:
                return CommandOutcome<RejectionTraceResponse>.Refused(ParserMemoryRefusal.From(projectPath, memory.Kill));
            case PanGlossOutcome.Refused refused:
                return TypedError(refused.StandardError) is { } typed
                    ? Refuse(RefusalCodes.ExplainPathsCaptureRefused, FailureReason.Refused,
                        $"PanGloss refused the rejection trace ({typed.Code}): {typed.Message}",
                        new Dictionary<string, string> { ["parserCode"] = typed.Code })
                    : CommandOutcome<RejectionTraceResponse>.Refused(
                        ParserExecutionRefusal.From(RefusalCodes.WordTraceParserRefused, projectPath, refused));
            case PanGlossOutcome.Unavailable unavailable:
                return CommandOutcome<RejectionTraceResponse>.Refused(new Refusal(RefusalCodes.WordTraceParserUnavailable,
                    FailureReason.Refused, unavailable.Detail, ParserNotFoundFact.Mark(null, unavailable.ExecutableMissing)));
            default:
                return Refuse(RefusalCodes.ExplainPathsCaptureLimit, FailureReason.Refused, outcome.Message);
        }
    }

    private static (string Code, string Message)? TypedError(string standardError)
    {
        foreach (var line in standardError.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(ErrorLinePrefix, StringComparison.Ordinal)) continue;
            try
            {
                using var json = JsonDocument.Parse(trimmed[ErrorLinePrefix.Length..]);
                var code = json.RootElement.GetProperty("code").GetString();
                var message = json.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
                if (code is not null) return (code, message ?? "no message");
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }
        return null;
    }

    private static string FooterError(JsonElement footer) =>
        footer.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty("code", out var code) ? $" ({code.GetString()})" : string.Empty;

    private static string? ProposalOf(string? at) =>
        string.IsNullOrWhiteSpace(at) || at == "baseline" ? null : at;

    internal static CommandOutcome<RejectionTraceResponse>? Check(string subject, string? at, int? maxPaths,
        int? wordTimeoutMs = null)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.EnumerateRunes().Count() > MaxWordScalars)
            return Refuse(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument,
                $"Give one word of 1 to {MaxWordScalars} characters.");
        if (maxPaths is < 1 or > RejectionTraceLimits.MaximumPaths)
            return Refuse(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument,
                $"The cap on paths must be 1 to {RejectionTraceLimits.MaximumPaths}; it was {maxPaths!.Value.ToString(CultureInfo.InvariantCulture)}.");
        if (wordTimeoutMs is <= 0)
            return Refuse(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument,
                $"The word timeout must be a positive number of milliseconds; it was {wordTimeoutMs.Value.ToString(CultureInfo.InvariantCulture)}.");
        if (ProposalOf(at) is { } proposal && !CanonicalId.TryParse(proposal, out _))
            return Refuse(RefusalCodes.ExplainPathsUnsupported, FailureReason.Refused,
                $"'{at}' is neither 'baseline' nor a Proposal id. Revision digests cannot be resolved yet.");
        return null;
    }

    /// <summary>The refusal for a path cap that is not a whole number in range.</summary>
    public static CommandOutcome<RejectionTraceResponse> InvalidCap(string text) =>
        Refuse(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument,
            $"The cap on paths must be 1 to {RejectionTraceLimits.MaximumPaths}; it was '{text}'.");

    private static CommandOutcome<RejectionTraceResponse> Refuse(
        string code, FailureReason reason, string message, IReadOnlyDictionary<string, string>? facts = null) =>
        CommandOutcome<RejectionTraceResponse>.Refused(new Refusal(code, reason, message, facts));
}
