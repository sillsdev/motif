using System.Text;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Workset;

/// <summary>
/// Builds the working set of one hypothesis: the cluster, its controls, its siblings and a sanity sample, capped. It
/// reads the hypothesis ledger and a saved copy of the project and never writes either. It does not yet add the words a Proposal touches.
/// </summary>
public static class WorksetBuildCommand
{
    /// <summary>Builds the working set of the hypothesis the request names.</summary>
    public static CommandOutcome<WorksetBuildResponse> Run(WorksetBuildRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var max = request.Max ?? WorksetPlanner.DefaultMax;
        var sanity = request.Sanity ?? WorksetPlanner.DefaultSanity;
        if (max is < 1 or > WorksetPlanner.MaximumMax)
            return Invalid($"--max must be from 1 to {WorksetPlanner.MaximumMax}.");
        if (sanity is < 0 or > WorksetPlanner.MaximumSanity)
            return Invalid($"--sanity must be from 0 to {WorksetPlanner.MaximumSanity}.");
        if (string.IsNullOrWhiteSpace(request.HypothesisId))
            return Invalid("Name the hypothesis with --hypothesis, such as H-3.");

        HypothesisRecord? hypothesis = null;
        var ledger = ProjectStoreCommand.ReadExisting(request.ProjectPath, NotFound(request.HypothesisId), (database, _) =>
        {
            hypothesis = new HypothesisRepository(database).Get(request.HypothesisId.Trim());
            return hypothesis is null ? NotFound(request.HypothesisId) : CommandOutcome<WorksetBuildResponse>.Success(Empty);
        });
        if (!ledger.Succeeded) return ledger;
        var found = hypothesis!;

        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<WorksetBuildResponse>.Refused(located.Refusal!);
        var project = located.Value!;
        var seed = request.Seed ?? WorksetPlanner.DefaultSeed(found.HypothesisId);
        try
        {
            return ProjectStoreCommand.RunOperation(request.ProjectPath, () => ProjectReadCache.ReadSaved(project, (_, cache) =>
            {
                var fold = QueryFold.Compile(QueryFold.ResolveProject(QueryFold.Default, FormsQueryCommand.ProjectFold(project)));
                var corpus = GroupQueryCommand.ReadCorpus(cache, out var notes);
                return CommandOutcome<WorksetBuildResponse>.Success(WorksetPlanner.Plan(found.HypothesisId, found.ChangeText,
                    found.Predictions, corpus, fold, max, sanity, seed, notes, FormSegmentation.Classes(cache)));
            }));
        }
        catch (QueryRefusalException refused)
        {
            return CommandOutcome<WorksetBuildResponse>.Refused(refused.Refusal);
        }
    }

    /// <summary>Writes one word per line, in UTF-8 without a signature, in the shape <c>--words</c> reads.</summary>
    public static void WriteWords(string path, IEnumerable<string> words) =>
        File.WriteAllText(path, string.Concat(words.Select(word => word + "\n")), new UTF8Encoding(false));

    private static readonly WorksetBuildResponse Empty = new("", [], 0, false, 0, 0, [], []);

    private static CommandOutcome<WorksetBuildResponse> NotFound(string id) =>
        CommandOutcome<WorksetBuildResponse>.Refused(new Refusal(RefusalCodes.HypothesisNotFound, FailureReason.NotFound,
            $"Hypothesis '{id}' was not found. Use an id that list hypotheses returns, such as H-1.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["hypothesisId"] = id }));

    private static CommandOutcome<WorksetBuildResponse> Invalid(string message) =>
        CommandOutcome<WorksetBuildResponse>.Refused(new Refusal(RefusalCodes.WorksetRequestInvalid, FailureReason.InvalidArgument, message));
}
