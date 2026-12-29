using SIL.Motif.Worker.Store;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>Finds the lexicon entry each grammar operation edits, so a review row names the word and not only the kind of change.</summary>
internal static class ReviewHeadwords
{
    /// <summary>
    /// The headword of the entry that owns the object each operation targets, keyed by operation id. An operation that
    /// targets nothing in the saved project, or an object no entry owns, has no key. <paramref name="notice"/> says so when the saved project could not be read.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> Of(SavedProjectRead saved, IReadOnlyList<DraftOperation> operations,
        out string? notice)
    {
        notice = null;
        var wanted = operations.Where(operation => operation.Target is not null).ToArray();
        if (wanted.Length == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            return ReadHeadwords(saved, wanted);
        }
        catch (ProjectSavingException)
        {
            notice = "Titles name no entry because the saved project could not be read (FieldWorks may be saving it). Review again in a moment.";
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, string> ReadHeadwords(SavedProjectRead saved, DraftOperation[] wanted)
    {
        return saved.Read((_, cache) =>
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            var repository = cache.ServiceLocator.ObjectRepository;
            foreach (var operation in wanted)
            {
                if (!CanonicalId.TryParse(operation.Target, out var target) ||
                    !repository.TryGetObject(target.ToGuid(), out var owner)) continue;
                while (owner is not null and not ILexEntry) owner = owner.Owner;
                if (owner is ILexEntry entry && entry.HeadWord?.Text is { Length: > 0 } headword)
                    found[operation.OperationId] = headword;
            }
            return found;
        });
    }
}
