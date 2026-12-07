using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using System.Globalization;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Reads which grammar objects spent one word's parser work, by parsing the word afresh with PanGloss's per-object work
/// counters on, against the Baseline or a Proposal's after grammar and under the limit a Trial of that scope runs under.
/// It reads the project and changes nothing; the parse is untraced, so its work is the work an ordinary parse spends.
/// </summary>
public static class WordWorkQuery
{
    /// <summary>How many objects PanGloss lists; the rest are counted in <see cref="WordWorkResponse.ObjectCount"/>.</summary>
    public const int ObjectsListed = 25;

    private const int MaxWordScalars = 256;

    /// <summary>Reads one word's work with an explicitly selected parser.</summary>
    public static CommandOutcome<WordWorkResponse> Read(
        string projectPath, string word, string? at, string? parserPath, CancellationToken cancellationToken = default,
        Action<string>? notice = null)
    {
        if (Check(word, at) is { } invalid) return invalid;
        using var invoker = new PanGlossInvoker(parserPath);
        return Read(projectPath, word, at, invoker, cancellationToken, notice);
    }

    internal static CommandOutcome<WordWorkResponse> Read(
        string projectPath, string word, string? at, IPanGlossInvoker invoker, CancellationToken cancellationToken,
        Action<string>? notice = null)
    {
        if (Check(word, at) is { } invalid) return invalid;
        var proposalId = string.IsNullOrWhiteSpace(at) || at == "baseline" ? null : at;
        return ProjectStoreCommand.ReadExisting(projectPath, TracedGrammar.NoBaseline<WordWorkResponse>(projectPath), (database, project) =>
        {
            using var parseLease = ProjectParseLease.TryAcquireQueued(database, cancellationToken);
            if (parseLease is null)
                return CommandOutcome<WordWorkResponse>.Refused(ProjectParseLease.BusyRefusal());
            var resolved = TracedGrammar.Resolve(database, project, proposalId, cancellationToken, notice);
            if (!resolved.Succeeded) return CommandOutcome<WordWorkResponse>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            ResolvedWorkLimit workLimit;
            try
            {
                workLimit = ProjectWorkLimit.ForTrace(database, project, traced.LimitTrialJobId);
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<WordWorkResponse>.Refused(ProjectWorkLimit.InvalidConfiguration(project, exception));
            }
            parseLease.Release();
            return Run(invoker, traced.FwDataPath, projectPath, word, traced.Described, workLimit, cancellationToken,
                text => LowercasePass.ForProjectIfNeeded(traced.FwDataPath, [text]).LowercaseOf(text));
        });
    }

    /// <summary>Parses the word on an exact grammar and shapes the costs; the seam the tests drive without a project.</summary>
    internal static CommandOutcome<WordWorkResponse> Run(
        IPanGlossInvoker invoker, string grammarPath, string projectPath, string word, string tracedAgainst,
        ResolvedWorkLimit workLimit, CancellationToken cancellationToken, Func<string, string?>? lowercaseOf = null)
    {
        CommandOutcome<WordWorkResponse> One(string text) => Shape(invoker.RunAsync(
            new PanGlossRequest.RuleCosts(grammarPath, text, ObjectsListed) { ParserWorkLimit = workLimit.Limit },
            "word-work:" + text, cancellationToken).GetAwaiter().GetResult(), projectPath, text, tracedAgainst, workLimit);
        var result = One(word);
        // FieldWorks' lowercase second pass, as --show steps runs it.
        if (!result.Succeeded || lowercaseOf?.Invoke(word) is not { } lower) return result;
        var lowerResult = One(lower);
        if (lowerResult.Refusal?.Code == RefusalCodes.WordTraceCancelled) return lowerResult;
        return CommandOutcome<WordWorkResponse>.Success(lowerResult.Succeeded
            ? result.Value! with { Lowercase = lowerResult.Value }
            : result.Value! with { LowercaseFailure = $"The read of the lowercase form '{lower}' failed: {lowerResult.Refusal!.Message}" });
    }

    internal static CommandOutcome<WordWorkResponse> Shape(
        PanGlossOutcome outcome, string projectPath, string word, string tracedAgainst, ResolvedWorkLimit workLimit)
    {
        switch (outcome)
        {
            case PanGlossOutcome.Completed completed:
                if (!PanGlossRuleCosts.TryRead(completed.Output, out var costs, out var error))
                    return Refuse(RefusalCodes.ExplainMalformed, FailureReason.Refused,
                        "PanGloss's per-rule work could not be read: " + error);
                return CommandOutcome<WordWorkResponse>.Success(Project(costs!, word, tracedAgainst, workLimit));
            case PanGlossOutcome.Cancelled:
                return Refuse(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled, "The read was cancelled.");
            case PanGlossOutcome.MemoryLimit memory:
                return CommandOutcome<WordWorkResponse>.Refused(ParserMemoryRefusal.From(projectPath, memory.Kill));
            case PanGlossOutcome.Refused refused:
                return CommandOutcome<WordWorkResponse>.Refused(
                    ParserExecutionRefusal.From(RefusalCodes.WordTraceParserRefused, projectPath, refused));
            case PanGlossOutcome.Unavailable unavailable:
                return CommandOutcome<WordWorkResponse>.Refused(new Refusal(RefusalCodes.WordTraceParserUnavailable,
                    FailureReason.Refused, unavailable.Detail, ParserNotFoundFact.Mark(null, unavailable.ExecutableMissing)));
            default:
                return Refuse(RefusalCodes.ExplainUnfinished, FailureReason.Refused, outcome.Message);
        }
    }

    private static WordWorkResponse Project(PanGlossRuleCosts costs, string word, string tracedAgainst, ResolvedWorkLimit workLimit)
    {
        double Share(long work) => costs.WorkSteps > 0 ? Math.Round((double)work / costs.WorkSteps, 4) : 0;
        var notes = new List<string>
        {
            "Parsed under " + workLimit.Describe() + ".",
            "Each row is one object in one stratum and direction; an object that reserved no work is not listed. " +
            "Work outside any object is the unattributed total.",
        };
        if (workLimit.Limit.Work is { } limit && limit > 0)
            notes.Add("The word used " + Math.Round((decimal)costs.WorkSteps * 100m / limit, 2).ToString("0.##", CultureInfo.InvariantCulture) +
                "% of the work limit" + (costs.Stopped ? "; the parse stopped before it finished, so these figures cover only the part of the search it reached." : "."));
        else if (costs.Stopped)
            notes.Add("The parse stopped before it finished, so these figures cover only the part of the search it reached.");
        if (!costs.Reproducible)
            notes.Add("The parse timed out, so these figures depend on how fast this computer ran; do not compare them with another run.");
        if (costs.ObjectCount > costs.Objects.Count)
            notes.Add($"{costs.Objects.Count.ToString(CultureInfo.InvariantCulture)} of {costs.ObjectCount.ToString(CultureInfo.InvariantCulture)} objects are listed.");
        return new WordWorkResponse(word, tracedAgainst, workLimit.Describe(), costs.WorkSteps, costs.AttributedWorkSteps,
            costs.UnattributedWorkSteps, costs.ObjectCount, costs.Stopped, costs.Reproducible,
            costs.Objects.Select(item => new WordWorkObject(item.Kind, CanonicalIdOf(item.Key), item.Key, item.Label, item.Stratum, item.Direction,
                item.WorkSteps, Share(item.WorkSteps), item.Attempts, item.Outputs)).ToArray())
        { Notes = notes };
    }

    /// <summary>The canonical Motif id of an authored object, whose parser key is its FieldWorks guid; null for any other key.</summary>
    internal static string? CanonicalIdOf(string key) =>
        Guid.TryParse(key, out var guid) && guid != Guid.Empty ? CanonicalId.FromGuid(guid).ToString() : null;

    internal static CommandOutcome<WordWorkResponse>? Check(string word, string? at)
    {
        if (string.IsNullOrWhiteSpace(word) || word.EnumerateRunes().Count() > MaxWordScalars)
            return Refuse(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument,
                $"Give one word of 1 to {MaxWordScalars} characters.");
        if (!string.IsNullOrWhiteSpace(at) && at != "baseline" && !CanonicalId.TryParse(at, out _))
            return Refuse(RefusalCodes.ExplainPathsUnsupported, FailureReason.Refused,
                $"'{at}' is neither 'baseline' nor a Proposal id. Revision digests cannot be resolved yet.");
        return null;
    }

    private static CommandOutcome<WordWorkResponse> Refuse(string code, FailureReason reason, string message) =>
        CommandOutcome<WordWorkResponse>.Refused(new Refusal(code, reason, message));
}
