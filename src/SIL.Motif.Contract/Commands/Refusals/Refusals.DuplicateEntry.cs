using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A new entry has the form, category and gloss of an entry the project or another Draft already has.</summary>
    public const string AuthorLexicalEntryDuplicate = "author-lexical-entry.duplicate";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsDuplicateEntry() =>
    [
        Spec(RefusalCodes.AuthorLexicalEntryDuplicate, FailureReason.Refused),
    ];
}
