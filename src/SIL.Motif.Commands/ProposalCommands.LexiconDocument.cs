using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>The registered composer verbs <c>import lexicon-document</c> runs.</summary>
    internal static readonly string[] LexiconDocumentComposers = ["compose-author-lexical-entry"];

    /// <summary>Stages the operations <paramref name="lower"/> returns for the scratch project as one step of an existing Draft.</summary>
    internal static CommandOutcome<ComposedOperationsResponse[]> StageLexiconDocument(string projectPath, string draftName, string file,
        int entries, Func<LcmCache, IReadOnlyList<OperationEnvelope>> lower, Actor actor, bool autonomous = false)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (PersonOnlyComposersRefusal(LexiconDocumentComposers, actor.IsAgent || autonomous) is { } personOnly)
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(personOnly);
        return ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            try
            {
                var steps = new List<ComposeStep>
                {
                    new(null, "ImportLexiconDocument", (cache, _) =>
                        (JsonSerializer.SerializeToElement(new { file, entries }), lower(cache)),
                        RunsComposers: LexiconDocumentComposers),
                    // The empty step makes the batch validate the last operation against the scratch project.
                    new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())),
                };
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor, autonomous: autonomous);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
        });
    }
}
