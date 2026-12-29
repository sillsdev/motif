using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Why a Text may not be deleted: the saved Selection names it, or an agent would discard a person's work.</summary>
internal static class TextDeletionRefusals
{
    internal static IReadOnlyList<Guid> Targets(IEnumerable<OperationEnvelope> operations) => operations
        .Where(operation => operation.Kind == LangProjectTextsDeleteOperationKinds.Delete && operation.Target is not null)
        .Select(operation => operation.Target!.Value.ToGuid()).Distinct().ToArray();

    internal static Refusal? Selected(MotifDatabase database, IEnumerable<OperationEnvelope> operations)
    {
        var targets = Targets(operations);
        if (targets.Count == 0) return null;
        var repository = new NamedSelectionRepository(database);
        foreach (var selection in new[] { repository.GetDefault(), repository.GetParsimony() })
        {
            if (selection is null) continue;
            var named = targets.Where(id => selection.TextIds.Contains(id) || selection.ExcludedTextIds.Contains(id))
                .Select(id => id.ToString("D")).ToArray();
            if (named.Length == 0) continue;
            return new Refusal(RefusalCodes.TextDeleteInSelection, FailureReason.Refused,
                $"The saved Selection '{selection.Name}' names Text {string.Join(", ", named)}, so it is not deleted. " +
                "Save the Selection without it (`selection set-default`), then try again.",
                ProposalCommands.Fact(("selection", selection.Name), ("textIds", string.Join(",", named))));
        }
        return null;
    }

    internal static Refusal? PersonWork(LcmCache cache, IReadOnlyList<Guid> targets, string next)
    {
        foreach (var id in targets)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id, out var found) || found is not IText text) continue;
            var deletion = TextDeletion.Of(cache, text);
            if (deletion.Work.Count == 0) continue;
            return new Refusal(RefusalCodes.ApplyTextWorkNeedsPerson, FailureReason.Refused,
                $"Text {id:D} holds a person's work ({deletion.WorkCounts}), which an agent does not delete. " +
                "Ask the person to run: " + next,
                ProposalCommands.Fact(("textId", id.ToString("D")), ("work", deletion.WorkCounts)));
        }
        return null;
    }
}
