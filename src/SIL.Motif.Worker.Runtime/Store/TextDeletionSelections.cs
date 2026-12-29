using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Worker.Store;

/// <summary>A Text a saved Selection holds is not deleted: compose, the Dry Run and Apply all ask here.</summary>
public static class TextDeletionSelections
{
    /// <summary>The Texts <paramref name="operations"/> delete.</summary>
    public static IReadOnlyList<Guid> Targets(IEnumerable<OperationEnvelope> operations) => operations
        .Where(operation => operation.Kind == LangProjectTextsDeleteOperationKinds.Delete && operation.Target is not null)
        .Select(operation => operation.Target!.Value.ToGuid()).Distinct().ToArray();

    /// <summary>Why the deletion is refused, naming the first Selection that holds a Text, or null.</summary>
    public static Refusal? Refusal(MotifDatabase database, IEnumerable<OperationEnvelope> operations)
    {
        var targets = Targets(operations);
        if (targets.Count == 0) return null;
        var repository = new NamedSelectionRepository(database);
        var chosen = repository.GetDefault()?.Name;
        var parsimony = repository.GetParsimony()?.Name;
        var names = new[] { chosen, parsimony }.OfType<string>().Concat(repository.Names()).Distinct(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (repository.Get(name) is not { } selection) continue;
            var named = targets.Where(id => selection.TextIds.Contains(id) || selection.ExcludedTextIds.Contains(id))
                .Select(id => id.ToString("D")).ToArray();
            if (named.Length == 0) continue;
            var (held, remedy) = name == chosen
                ? ("The Default Selection", "`selection set-default --name \"" + name + "\"` without it")
                : name == parsimony
                    ? ("The Parsimony Selection", "`selection set-parsimony --name \"" + name + "\" --texts <ids>` without it")
                    : ("The saved Selection", "`selection set-default --name \"" + name +
                        "\"` without it, then make your Default the Default again");
            return new Refusal(RefusalCodes.TextDeleteInSelection, FailureReason.Refused,
                $"{held} '{name}' names Text {string.Join(", ", named)}, so it is not deleted. Save it with {remedy}, " +
                "then try again.",
                new Dictionary<string, string> { ["selection"] = name, ["textIds"] = string.Join(",", named) });
        }
        return null;
    }
}
