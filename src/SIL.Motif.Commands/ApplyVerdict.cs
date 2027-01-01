using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Commands;

/// <summary>
/// What <c>apply --proposal</c> would answer for one Proposal and actor now, asked without applying. It delegates to
/// <see cref="ProposalApplyEvaluator.Evaluate"/> on the store and a private copy of the saved project, writing neither.
/// </summary>
internal static class ApplyVerdict
{
    /// <summary>The first refusal Apply would give, or why that could not be worked out; neither when it would go through.</summary>
    internal sealed record Answer(Refusal? Refusal, string? Unknown = null, string? Status = null,
        bool NoNotebook = false);

    internal static Answer Read(string projectPath, string proposalId, Actor actor, string? parserPath = null)
    {
        try
        {
            using var parser = parserPath is null ? null : AmbientEnvironment.Push(new Dictionary<string, string?>
            {
                [PanGlossExecutable.PathVariable] = parserPath,
            });
            string? status = null;
            var read = ProjectStoreCommand.ReadExisting(projectPath,
                CommandOutcome<Answer>.Success(new Answer(null, "The project has no Motif store.")),
                (database, project) =>
                {
                    using var saved = new SavedProjectRead(project);
                    var spec = new ApplyRequestSpec(project.FullFwDataPath, proposalId, actor,
                        ApplyDryRunSource.Trial, ParserPath: parserPath);
                    var evaluation = ProposalApplyEvaluator.Evaluate(database, project, spec,
                        ApplyInspectionDepth.VerdictOnCopy, saved: saved,
                        preloaded: new ApplyPreloaded(OnStatus: value => status = value));
                    return CommandOutcome<Answer>.Success(
                        new Answer(evaluation.FirstRefusal, evaluation.Unknown, evaluation.Status, evaluation.NoNotebook));
                });
            var result = read.Succeeded ? read.Value! : new Answer(null, read.Refusal!.Message);
            return result with { Status = status };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new Answer(null, exception.Message);
        }
    }
}
