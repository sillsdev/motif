using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Whether the Motif and PanGloss builds that made a Trial are the builds Apply runs on. A Trial's verdict holds only for the
/// build that produced it, because builds change parse and Affected Set semantics. Every route that lets a Trial authorise an Apply
/// asks <see cref="Refuse"/>, so they cannot answer differently.
/// </summary>
internal static class TrialBuildCheck
{
    /// <summary>The build this process runs on.</summary>
    /// <param name="parserPath">The parser the Trial or Apply uses, or null for the one the runner would launch.</param>
    internal static TrialBuild Running(string? parserPath) =>
        TrialBuildIdentity.Running(parserPath ?? JobRunnerLaunchOptions.ResolveParserPath());

    /// <summary><see cref="Refuse"/> for the build that made a stored Trial job; a job that is gone records none.</summary>
    internal static Refusal? RefuseJob(MotifDatabase database, string project, string proposalId, string trialJobId,
        string? parserPath = null)
    {
        var job = new JobRepository(database).GetWithoutDryRun(trialJobId);
        return Refuse(TrialBuildIdentity.MadeBy(job?.ResultJson), project, proposalId, trialJobId, parserPath);
    }

    /// <summary>
    /// The refusal when the Trial's recorded build differs from the running one or is missing, else null. A build with no
    /// source SHA matches only the same compiled assemblies, and a PanGloss version nobody could read matches nothing.
    /// </summary>
    /// <param name="recorded">The build the Trial records, or null.</param>
    /// <param name="project">The project's fwdata path, for the command to re-run.</param>
    /// <param name="proposalId">The Proposal the Trial measured.</param>
    /// <param name="trialJobId">The Trial's job id.</param>
    /// <param name="parserPath">The parser Apply would use, or null.</param>
    /// <param name="runningBuild">The running build, for a test that stands one in; null reads this process's.</param>
    internal static Refusal? Refuse(TrialBuild? recorded, string project, string proposalId, string trialJobId,
        string? parserPath = null, TrialBuild? runningBuild = null)
    {
        var running = runningBuild ?? Running(parserPath);
        Refusal Refused(string what) => new(RefusalCodes.ApplyTrialBuildDiffers, FailureReason.Refused,
            $"Trial {trialJobId} cannot authorize this Apply: {what} A Trial's verdict holds only for the build that made it, " +
            $"so nothing was applied. Run the Trial again on this build: {TrialAdvice.Command(project, proposalId)}",
            new Dictionary<string, string>
            {
                ["proposalId"] = proposalId,
                ["trialJobId"] = trialJobId,
                ["trialBuild"] = recorded?.Describe() ?? "none recorded",
                ["runningBuild"] = running.Describe(),
            });
        if (recorded is null)
            return Refused($"it records no Motif or PanGloss build (an older background runner writes none; stop it with " +
                $"`motif worker stop`), and this build is {running.Describe()}.");
        var named = $"It was made by {recorded.Describe()}, and this build is {running.Describe()}.";
        if (!recorded.IsSameMotifAs(running)) return Refused($"the Motif build differs. {named}");
        if (recorded.PanglossVersion is null || !string.Equals(recorded.PanglossVersion, running.PanglossVersion, StringComparison.Ordinal))
            return Refused($"the PanGloss version differs or is unknown. {named}");
        return null;
    }
}
