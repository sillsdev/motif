using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A decisions file could not be read, or is empty or not UTF-8.</summary>
    public const string WordDecisionFileInvalid = "word-decision.file-invalid";
    /// <summary>A decisions file is over 50,000 rows or 20 MB; split it and run each part.</summary>
    public const string WordDecisionFileTooLarge = "word-decision.file-too-large";
    /// <summary>A strict import had a row it could not take, so it staged nothing.</summary>
    public const string WordDecisionRowsRefused = "word-decision.rows-refused";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWordDecision() =>
    [
        Spec(RefusalCodes.WordDecisionFileInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.WordDecisionFileTooLarge, FailureReason.InvalidArgument),
        Spec(RefusalCodes.WordDecisionRowsRefused, FailureReason.Refused),
    ];
}
