using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A disposition request names no form, a malformed form, an unknown category, no evidence, or a wrong intended form.</summary>
    public const string DispositionInvalid = "disposition.invalid";
    /// <summary>A word type already stands with another disposition and the write did not ask to replace it.</summary>
    public const string DispositionContradiction = "disposition.contradiction";
    /// <summary>A disposition file is over 50,000 rows or 20 MB; split it and run each part.</summary>
    public const string DispositionFileTooLarge = "disposition.file-too-large";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsDisposition() =>
    [
        Spec(RefusalCodes.DispositionInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.DispositionContradiction, FailureReason.Refused),
        Spec(RefusalCodes.DispositionFileTooLarge, FailureReason.InvalidArgument),
    ];
}
