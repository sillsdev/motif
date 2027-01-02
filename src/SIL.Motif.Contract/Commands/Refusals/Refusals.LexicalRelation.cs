using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The selected object is not a lexical relation type in the project's lexical references list.</summary>
    public const string LexicalRelationInvalidType = "lexical-relation.invalid-type";
    /// <summary>The selected target is not a lexical entry or sense.</summary>
    public const string LexicalRelationInvalidTarget = "lexical-relation.invalid-target";
    /// <summary>The selected target kind (entry or sense) is not allowed by the relation type's mapping type.</summary>
    public const string LexicalRelationIncompatibleTarget = "lexical-relation.incompatible-target";
    /// <summary>A lexical relation cannot link an entry or sense to itself.</summary>
    public const string LexicalRelationSelfLink = "lexical-relation.self-link";
    /// <summary>The lexical relation already links the requested targets.</summary>
    public const string LexicalRelationAlreadyExists = "lexical-relation.already-exists";
    /// <summary>No matching lexical relation link exists to remove.</summary>
    public const string LexicalRelationNotFound = "lexical-relation.not-found";
    /// <summary>The lexical relation changed after the edit was composed.</summary>
    public const string LexicalRelationStale = "lexical-relation.stale";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsLexicalRelation() =>
    [
        Spec(RefusalCodes.LexicalRelationInvalidType, FailureReason.Refused),
        Spec(RefusalCodes.LexicalRelationInvalidTarget, FailureReason.Refused),
        Spec(RefusalCodes.LexicalRelationIncompatibleTarget, FailureReason.Refused),
        Spec(RefusalCodes.LexicalRelationSelfLink, FailureReason.Refused),
        Spec(RefusalCodes.LexicalRelationAlreadyExists, FailureReason.Refused),
        Spec(RefusalCodes.LexicalRelationNotFound, FailureReason.Refused),
        Spec(RefusalCodes.LexicalRelationStale, FailureReason.Refused),
    ];
}
