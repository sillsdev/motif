using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string TextsWordsCancelled = "texts.words-cancelled";
    public const string TextsEvidenceChanged = "texts.evidence-changed";
    /// <summary>The exact source occurrence is absent from the Baseline.</summary>
    public const string TextsOccurrenceNotFound = "texts.occurrence-not-found";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsTexts() =>
    [
        Spec(RefusalCodes.TextsWordsCancelled, FailureReason.Cancelled),
        Spec(RefusalCodes.TextsEvidenceChanged, FailureReason.Refused),
        Spec(RefusalCodes.TextsOccurrenceNotFound, FailureReason.Refused),
    ];
}
