using SIL.Motif.Contract.Responses;
using System.Linq;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands;

/// <summary>The <c>config</c> verb: showing a project's resolved Assessment configuration.</summary>
/// <remarks>
/// <see cref="ProjectConfigurationReader"/> is the seam that turns <c>&lt;project&gt;.motif.toml</c>, or its
/// absence, into one resolved <see cref="ProjectConfiguration"/> with every default already applied; this
/// class only projects that result, the same way every other read verb projects its result.
/// </remarks>
public static class ConfigCommands
{
    /// <summary>The resolved project configuration.</summary>
    public static CommandOutcome<ProjectConfigurationProjection> Show(ShowConfigRequest request) =>
        ProjectStoreCommand.RunOperation(request.FwDataPath, () =>
        {
            var located = ProjectStoreCommand.LocateProject(request.FwDataPath);
            if (!located.Succeeded) return CommandOutcome<ProjectConfigurationProjection>.Refused(located.Refusal!);
            var project = located.Value!;
            try
            {
                var configuration = new ProjectConfigurationReader().Read(project);
                return CommandOutcome<ProjectConfigurationProjection>.Success(ToProjection(configuration, project));
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<ProjectConfigurationProjection>.Refused(new Refusal(
                    "config.invalid", FailureReason.Refused, exception.Message,
                    new Dictionary<string, string> { ["configPath"] = ProjectConfigurationReader.PathFor(project) }));
            }
        });

    private static ProjectConfigurationProjection ToProjection(ProjectConfiguration configuration, ProjectLocator project) => new(
        configuration.GateOnRegression,
        configuration.Scopes
            .Select(scope => new AssessmentScopeProjection(
                scope.Name, scope.Query, scope.Assessor, scope.Collect,
                (long)scope.PerWordLimit.TotalMilliseconds, scope.PerWordParserWorkLimit))
            .ToArray()) {
            GateWordSets = configuration.GateWordSets,
            UnlistedWordSets = configuration.UnlistedWordSets is { Count: > 0 } unlisted ? unlisted : null,
            ParsimonyBlockOn = configuration.ParsimonyBlockOn,
            ParsimonyFold = configuration.ParsimonyFold,
            ParserWorkLimit = configuration.ParserWorkLimit,
            SecondPassWorkLimit = configuration.SecondPassWorkLimit,
            AffectedBudgetMs = configuration.AffectedBudgetMs,
            MaxWords = configuration.MaxWords,
            MayRemoveUnknownAuthor = configuration.MayRemoveUnknownAuthor,
            RefuseListedStemGuesses = configuration.RefuseListedStemGuesses,
            RefuseListedStemGuessesNoEffect =
                configuration.RefuseListedStemGuesses && !ListedStemGuesses.GuessesRoots(project.FullFwDataPath)
                    ? "The project's root guessing is off, so there is no guess to refuse."
                    : null,
        };
}
