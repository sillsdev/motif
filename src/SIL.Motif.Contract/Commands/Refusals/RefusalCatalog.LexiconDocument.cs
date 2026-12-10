using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsLexiconDocument() =>
    [
        Spec(RefusalCodes.LexiconDocumentFileUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.LexiconDocumentSchemaUnsupported, FailureReason.InvalidArgument),
        Spec(RefusalCodes.LexiconDocumentInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.LexiconDocumentNothingToStage, FailureReason.Refused),
        Spec(RefusalCodes.LexiconDocumentChangedSincePreview, FailureReason.Refused),
        Spec(RefusalCodes.LexiconDocumentGuidTaken, FailureReason.Refused),
    ];
}
