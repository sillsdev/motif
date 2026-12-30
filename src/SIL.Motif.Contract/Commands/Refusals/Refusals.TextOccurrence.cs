using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The text, paragraph, segment, index, or target analysis/gloss/wordform is invalid.</summary>
    public const string TextOccurrenceInvalidTarget = "text-occurrence.invalid-target";

    /// <summary>The segment occurrence at the given index is punctuation rather than a word.</summary>
    public const string TextOccurrencePunctuation = "text-occurrence.punctuation";

    /// <summary>The target analysis, gloss, or wordform belongs to a different wordform.</summary>
    public const string TextOccurrenceWrongWordform = "text-occurrence.wrong-wordform";

    /// <summary>The segment occurrence changed since the Draft was composed.</summary>
    public const string TextOccurrenceStale = "text-occurrence.stale";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsTextOccurrence() =>
    [
        Spec(RefusalCodes.TextOccurrenceInvalidTarget, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TextOccurrencePunctuation, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TextOccurrenceWrongWordform, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TextOccurrenceStale, FailureReason.Refused),
    ];
}
