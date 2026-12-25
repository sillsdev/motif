using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The limits a parse-based read runs under: the ones Assess and Trial resolve through <see cref="ParseRunLimits"/>, or
/// the frozen limits of the Trial a read of a Proposal or <c>trial:</c> state follows, so a read stops a word where they did.
/// </summary>
internal static class ParseReadLimits
{
    /// <summary>Resolves the effective <c>max-words</c> limit: flag, then <c>[parser] max-words</c>, then 1000.</summary>
    internal static MaxWordsLimit ResolveMaxWords(string? projectPath, string? requested)
    {
        if (requested is not null)
        {
            try { return MaxWordsLimit.Parse(requested); }
            catch (ArgumentException)
            {
                throw new QueryRefusalException(new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument,
                    $"--max-words must be a positive whole number or 'all', not '{requested}'."));
            }
            catch (FormatException)
            {
                throw new QueryRefusalException(new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument,
                    $"--max-words must be a positive whole number or 'all', not '{requested}'."));
            }
        }
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var located = ProjectStoreCommand.LocateProject(projectPath);
            if (located.Succeeded)
            {
                try { return new ProjectConfigurationReader().Read(located.Value!).EffectiveMaxWords; }
                catch (ProjectConfigurationException exception)
                {
                    throw new QueryRefusalException(ProjectWorkLimit.InvalidConfiguration(located.Value!, exception));
                }
            }
        }
        return MaxWordsLimit.Default;
    }

    /// <summary>The limits for a read of <paramref name="at"/> in <paramref name="projectPath"/>.</summary>
    internal static ParseLimitsUsed For(string? projectPath, string? at, string? parserPath)
    {
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var located = ProjectStoreCommand.LocateProject(projectPath);
            if (located.Succeeded)
            {
                try { if (FromStore(projectPath, at, parserPath) is { } found) return found; }
                catch (ProjectConfigurationException exception)
                {
                    throw new QueryRefusalException(ProjectWorkLimit.InvalidConfiguration(located.Value!, exception));
                }
            }
        }
        if (at is not null && at.StartsWith(TrialPrefix, StringComparison.Ordinal)) throw new QueryRefusalException(TrialNotFound(at["trial:".Length..]));
        var rate = ParserWorkLimitEstimator.TypicalMachineRate;
        var typical = ParseRunLimits.Resolve(SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), rate);
        var second = ParseRunLimits.SecondPass(rate, null, typical.PerWordParserWorkLimit, typical.PerWordLimit);
        return new ParseLimitsUsed(typical.PerWordParserWorkLimit, Milliseconds(typical), "the default: the project has no store") { SecondPass = Pass(second) };
    }

    private static ParseLimitsUsed? FromStore(string projectPath, string? at, string? parserPath)
    {
        ParseLimitsUsed? found = null;
        var absent = CommandOutcome<object>.Success(new object());
        ProjectStoreCommand.ReadExisting(projectPath, absent, (database, project) =>
        {
            found = FrozenBy(database, project, at);
            if (found is null && JobCommands.ResolveTrialLimits(database, project, null, parserPath) is { } adopted)
                found = Used(adopted.Limits, "the project's current limits, as a new Trial would freeze them");
            return CommandOutcome<object>.Success(new object());
        });
        return found;
    }

    // A Proposal or trial: state reads under its Trial's frozen limits, so the capped words agree.
    private static ParseLimitsUsed? FrozenBy(MotifDatabase database, ProjectLocator project, string? at)
    {
        if (at is null) return null;
        string? jobId = null;
        if (at.StartsWith(TrialPrefix, StringComparison.Ordinal))
        {
            jobId = at[TrialPrefix.Length..];
            if (new JobRepository(database).Get(jobId) is not { Kind: JobCommands.TrialKind }) throw new QueryRefusalException(TrialNotFound(jobId));
        }
        else if (CanonicalId.TryParse(at, out _)) jobId = Trials.LatestFor(database, project, at)?.JobId;
        if (jobId is null || TrialFrozenLimits.FrozenLimits(database, jobId) is not { } frozen) return null;
        return Used(frozen, $"frozen by Trial job {jobId}");
    }

    private const string TrialPrefix = "trial:";

    private static Refusal TrialNotFound(string jobId) => new(RefusalCodes.QueryTrialNotFound, FailureReason.NotFound,
        $"No Trial job '{jobId}' in this project, so there are no frozen limits to read under. Next: run `motif jobs list` for the Trial job ids, " +
        "or read `--at <proposalId>` to use that Proposal's newest Trial.", new Dictionary<string, string>(StringComparer.Ordinal) { ["job"] = jobId });

    private static ParseLimitsUsed Used(TrialLimits limits, string source) =>
        new(limits.PerWordParserWorkLimit, Milliseconds(limits), source) { SecondPass = limits.SecondPass is { } second ? Pass(second) : null };

    private static ParsePassLimits Pass(TrialLimits limits) => new(limits.PerWordParserWorkLimit, Milliseconds(limits));

    private static int? Milliseconds(TrialLimits limits) =>
        limits.PerWordLimit is { } time ? (int)Math.Min(time.TotalMilliseconds, int.MaxValue) : null;
}
